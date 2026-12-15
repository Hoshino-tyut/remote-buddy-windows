// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Core.Protocols;
using RemoteBuddy.Platform.Windows.Input;
using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Radios;
using Windows.Foundation;
using Windows.Security.Cryptography;

namespace RemoteBuddy.Platform.Windows.Bluetooth;

public sealed class WindowsNewRemoteProbeBackend : INewRemoteProbeBackend
{
    private static readonly Guid DeviceInformationServiceUuid = new("0000180A-0000-1000-8000-00805F9B34FB");
    private static readonly Guid BatteryServiceUuid = new("0000180F-0000-1000-8000-00805F9B34FB");
    private static readonly Guid HidReportMapUuid = new("00002A4B-0000-1000-8000-00805F9B34FB");
    private static readonly HashSet<string> ReadableDisUuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "2A29", "2A24", "2A26", "2A27", "2A28", "2A50", "2A19"
    };
    private static readonly HashSet<string> StandardSkipVoiceServiceUuids = new(StringComparer.OrdinalIgnoreCase)
    {
        "1800", "1801", "180A", "180F", "1812"
    };

    private BluetoothLEDevice? _probeBleDevice;
    private GattSession? _probeGattSession;
    private readonly List<GattDeviceService> _retainedServices = [];
    private readonly List<GattCharacteristic> _voiceSubscribedCharacteristics = [];
    private GattCharacteristic? _atvvTx;
    private GattCharacteristic? _atvvAudio;
    private GattCharacteristic? _atvvControl;
    private ATVVCapabilities? _parsedCapabilities;
    private TaskCompletionSource<byte[]>? _capsResponseTcs;

    private NewRemoteProbeVoiceTestMode? _activeVoiceMode;
    private Action<NewRemoteProbeVoicePacketEvent>? _voiceControlCallback;
    private Action<string, byte[]>? _voiceAudioCallback;
    private Action<string>? _voiceHostMicOpenCallback;
    private Action<byte[]>? _voiceObservedFrameCallback;
    private Action<string>? _voiceLogCallback;
    private long _voiceStartTickMs;
    private TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs>? _voiceValueHandler;

    private readonly List<DirectHidStream> _directStreams = [];
    private NewRemoteProbeHidCandidate? _activeHidCandidate;
    private Action<NewRemoteProbeHidEventSample>? _hidCallback;
    private long _hidStartTickMs;
    private readonly List<(ushort UsagePage, ushort Usage)> _registeredExtraRawUsages = [];

    private NewRemoteProbeEtwCapture? _etwCapture;
    private Action<NewRemoteProbeEtwEvent>? _etwCallback;
    private long _etwStartTickMs;
    private bool _disposed;

    public bool IsAdministrator => BluetoothAdapterHelper.IsAdministrator();
    public bool IsBthPortRegistryConfigured => BthPortRegistryHelper.IsConfigured();

    public async Task<bool> IsBluetoothAvailableAsync(CancellationToken ct = default)
    {
        try
        {
            var adapter = await BluetoothAdapter.GetDefaultAsync().AsTask(ct).ConfigureAwait(false);
            if (adapter == null) return false;
            var radio = await adapter.GetRadioAsync().AsTask(ct).ConfigureAwait(false);
            return radio != null && radio.State == RadioState.On;
        }
        catch
        {
            return false;
        }
    }

    public async Task<IReadOnlyList<NewRemoteProbeBleCandidate>> DiscoverBleCandidatesAsync(CancellationToken ct = default)
    {
        var results = new Dictionary<string, NewRemoteProbeBleCandidate>(StringComparer.OrdinalIgnoreCase);
        try
        {
            string selector = BluetoothLEDevice.GetDeviceSelectorFromPairingState(true);
            string[] requestedProperties =
            [
                "System.Devices.Aep.IsConnected",
                "System.Devices.ContainerId",
                "System.Devices.Aep.DeviceAddress"
            ];
            var infos = await DeviceInformation.FindAllAsync(selector, requestedProperties).AsTask(ct).ConfigureAwait(false);
            foreach (var info in infos)
            {
                if (ct.IsCancellationRequested) break;
                bool isConnected = info.Properties.TryGetValue("System.Devices.Aep.IsConnected", out var connObj) && connObj is true;
                Guid? containerId = info.Properties.TryGetValue("System.Devices.ContainerId", out var contObj) && contObj is Guid cg && cg != Guid.Empty
                    ? cg
                    : null;
                ulong address = 0;
                if (info.Properties.TryGetValue("System.Devices.Aep.DeviceAddress", out var addrObj) && addrObj is string addrStr)
                {
                    address = ParseBluetoothAddressString(addrStr);
                }

                if (address == 0)
                {
                    try
                    {
                        using var dev = await BluetoothLEDevice.FromIdAsync(info.Id).AsTask(ct).ConfigureAwait(false);
                        if (dev != null)
                        {
                            address = dev.BluetoothAddress;
                            if (!isConnected)
                                isConnected = dev.ConnectionStatus == BluetoothConnectionStatus.Connected;
                        }
                    }
                    // 读不到设备详情就留着地址 0：候选照样按名字列出来，不因一台读不到拖垮整张列表。
                    catch { }
                }

                string name = string.IsNullOrWhiteSpace(info.Name)
                    ? $"Unnamed BLE ({NewRemoteProbeBleCandidate.FormatBluetoothAddress(address)})"
                    : info.Name.Trim();
                results[info.Id] = new NewRemoteProbeBleCandidate(
                    Id: info.Id,
                    BluetoothAddress: address,
                    Name: name,
                    IsConnected: isConnected,
                    ContainerId: containerId,
                    MatchedServiceUuids: []);
            }
        }
        catch (OperationCanceledException) { /* 取消属正常结束，不需要处理 */ }
        catch (Exception ex)
        {
            AppLogger.Warn($"BLE candidate discovery error: {ex.Message}", nameof(WindowsNewRemoteProbeBackend));
        }

        return results.Values
            .OrderByDescending(c => c.IsConnected)
            .ThenBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public IReadOnlyList<NewRemoteProbeHidCandidate> DiscoverHidCandidates()
    {
        var grouped = new Dictionary<string, HidGroupBuilder>(StringComparer.OrdinalIgnoreCase);
        var paths = HidDeviceReader.EnumerateHidDevicePaths();
        foreach (string path in paths)
        {
            if (!HidDeviceReader.IsBluetoothHidPath(path, out string transport)) continue;
            var info = HidDeviceReader.QueryDeviceInfo(path);
            if (info == null) continue;

            ulong addr = HidDeviceReader.TryExtractBluetoothAddressFromHidPath(path);
            Guid? containerId = RawInputReceiver.GetDeviceContainerId(path);
            ushort vid = info.VendorId ?? 0;
            ushort pid = info.ProductId ?? 0;

            string key = addr != 0
                ? $"addr:{addr:X12}"
                : containerId is { } cid && cid != Guid.Empty
                    ? $"cid:{cid:N}"
                    : $"vidpid:{vid:X4}:{pid:X4}:{info.ProductName ?? "unknown"}";

            if (!grouped.TryGetValue(key, out var builder))
            {
                string displayName = !string.IsNullOrWhiteSpace(info.ProductName)
                    ? info.ProductName!
                    : (vid != 0 ? $"HID {vid:X4}:{pid:X4}" : $"Bluetooth HID ({(addr != 0 ? NewRemoteProbeBleCandidate.FormatBluetoothAddress(addr) : "unknown")})");
                builder = new HidGroupBuilder(key, displayName, vid, pid, info.VersionNumber, addr, containerId, transport);
                grouped[key] = builder;
            }
            else
            {
                builder.MergeMetadata(info.ProductName, info.VersionNumber, addr, containerId, transport);
            }

            bool isKeyboard = info.UsagePage == 0x01 && info.Usage == 0x06;
            bool isMouse = info.UsagePage == 0x01 && info.Usage == 0x02;
            builder.Collections.Add(new NewRemoteProbeHidCollection(
                Path: path,
                UsagePage: info.UsagePage,
                Usage: info.Usage,
                InputReportByteLength: info.InputReportByteLength,
                OutputReportByteLength: info.OutputReportByteLength,
                FeatureReportByteLength: info.FeatureReportByteLength,
                IsKeyboardCollection: isKeyboard,
                IsMouseCollection: isMouse));
        }

        return grouped.Values
            .Select(b => b.Build())
            .OrderBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public async Task<NewRemoteProbeBleResult> ProbeBluetoothAsync(
        NewRemoteProbeBleCandidate candidate,
        Action<string> log,
        CancellationToken ct = default)
    {
        ReleaseBleResources();

        var metadata = new NewRemoteProbeDeviceMetadata
        {
            BleName = candidate.Name,
            BluetoothAddress = candidate.BluetoothAddress
        };
        var gattServices = new List<NewRemoteProbeGattService>();
        var atvvSummary = new NewRemoteProbeAtvvSummary();
        ushort? atvvAudioHandle = null;
        string? reportDescriptorHex = null;

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
        var token = timeoutCts.Token;

        try
        {
            log($"BLE opening device name={candidate.Name} addr=0x{candidate.BluetoothAddress:X12}");
            BluetoothLEDevice? device = null;
            if (!string.IsNullOrEmpty(candidate.Id))
            {
                device = await BluetoothLEDevice.FromIdAsync(candidate.Id).AsTask(token).ConfigureAwait(false);
            }
            if (device == null && candidate.BluetoothAddress != 0)
            {
                device = await BluetoothLEDevice.FromBluetoothAddressAsync(candidate.BluetoothAddress).AsTask(token).ConfigureAwait(false);
            }
            if (device == null)
            {
                log("BLE open failed: BluetoothLEDevice null");
                return new NewRemoteProbeBleResult(false, "无法打开选中的蓝牙设备对象", metadata, gattServices, atvvSummary, null, null, null);
            }

            _probeBleDevice = device;
            if (!string.IsNullOrWhiteSpace(device.Name))
                metadata.BleName = device.Name.Trim();
            if (device.BluetoothAddress != 0)
                metadata.BluetoothAddress = device.BluetoothAddress;

            try
            {
                _probeGattSession = await GattSession.FromDeviceIdAsync(device.BluetoothDeviceId).AsTask(token).ConfigureAwait(false);
                if (_probeGattSession != null)
                {
                    metadata.GattMaxPduBytes = _probeGattSession.MaxPduSize;
                    log($"BLE GattSession MaxPduSize={_probeGattSession.MaxPduSize}");
                }
            }
            catch (Exception ex)
            {
                log($"BLE GattSession info unavailable: {ex.Message}");
            }

            var servicesResult = await device.GetGattServicesAsync(BluetoothCacheMode.Uncached).AsTask(token).ConfigureAwait(false);
            if (servicesResult.Status != GattCommunicationStatus.Success || servicesResult.Services.Count == 0)
            {
                DisposeGattServices(servicesResult.Services);
                servicesResult = await device.GetGattServicesAsync(BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
            }

            if (servicesResult.Status != GattCommunicationStatus.Success)
            {
                string err = $"GATT service discovery failed: {servicesResult.Status}";
                log(err);
                DisposeGattServices(servicesResult.Services);
                return new NewRemoteProbeBleResult(false, err, metadata, gattServices, atvvSummary, null, null, null);
            }

            log($"BLE services_discovered count={servicesResult.Services.Count}");

            foreach (var service in servicesResult.Services)
            {
                string serviceShort = FormatShortOrFullUuid(service.Uuid);
                bool isAtvvService = service.Uuid == ATVVProtocol.ServiceUuid;
                if (isAtvvService) atvvSummary.ServiceDetected = true;

                bool keepService = isAtvvService;
                var charsList = new List<NewRemoteProbeGattCharacteristic>();

                var charsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Uncached).AsTask(token).ConfigureAwait(false);
                if (charsResult.Status != GattCommunicationStatus.Success || charsResult.Characteristics.Count == 0)
                {
                    charsResult = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(token).ConfigureAwait(false);
                }

                if (charsResult.Status == GattCommunicationStatus.Success)
                {
                    foreach (var ch in charsResult.Characteristics)
                    {
                        string charUuid = FormatShortOrFullUuid(ch.Uuid);
                        var props = GetPropertyNames(ch.CharacteristicProperties);
                        ushort? attrHandle = ch.AttributeHandle > 0 ? ch.AttributeHandle : null;

                        if (ch.Uuid == ATVVProtocol.TransmitUuid)
                        {
                            _atvvTx = ch;
                            atvvSummary.TransmitCharacteristicFound = true;
                        }
                        else if (ch.Uuid == ATVVProtocol.AudioUuid)
                        {
                            _atvvAudio = ch;
                            atvvSummary.AudioCharacteristicFound = true;
                            atvvAudioHandle = attrHandle;
                        }
                        else if (ch.Uuid == ATVVProtocol.ControlUuid)
                        {
                            _atvvControl = ch;
                            atvvSummary.ControlCharacteristicFound = true;
                        }

                        if (!StandardSkipVoiceServiceUuids.Contains(serviceShort) &&
                            (ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify) ||
                             ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate)))
                        {
                            keepService = true;
                        }

                        string? readHex = null;
                        string? readUtf8 = null;

                        if (ReadableDisUuids.Contains(charUuid) &&
                            ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                        {
                            byte[]? bytes = await TryReadCharacteristicBytesAsync(ch, token).ConfigureAwait(false);
                            if (bytes is { Length: > 0 })
                            {
                                readHex = NewRemoteProbeAudioStreamStats.FormatHexSpaced(bytes);
                                readUtf8 = charUuid is "2A50" or "2A19" ? null : RemoteDeviceInformation.DecodeDeviceString(bytes);
                                ApplyDisMetadata(charUuid, bytes, readUtf8, readHex, metadata);
                            }
                        }
                        else if (ch.Uuid == HidReportMapUuid &&
                                 ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Read))
                        {
                            byte[]? mapBytes = await TryReadCharacteristicBytesAsync(ch, token).ConfigureAwait(false);
                            if (mapBytes is { Length: > 0 })
                            {
                                reportDescriptorHex = Convert.ToHexString(mapBytes);
                            }
                        }

                        charsList.Add(new NewRemoteProbeGattCharacteristic(
                            Uuid: charUuid,
                            AttributeHandle: attrHandle,
                            Properties: props,
                            ReadValueHex: readHex,
                            ReadValueUtf8: readUtf8));
                    }
                }

                gattServices.Add(new NewRemoteProbeGattService(
                    Uuid: serviceShort,
                    AttributeHandle: service.AttributeHandle > 0 ? service.AttributeHandle : null,
                    Characteristics: charsList));

                if (keepService)
                    _retainedServices.Add(service);
                else
                    service.Dispose();
            }

            gattServices.Sort((a, b) => string.Compare(a.Uuid, b.Uuid, StringComparison.OrdinalIgnoreCase));

            if (atvvSummary.ServiceDetected && _atvvTx != null && _atvvControl != null)
            {
                await ProbeAtvvCapabilitiesAsync(atvvSummary, log, token).ConfigureAwait(false);
            }

            log($"BLE probe completed services={gattServices.Count}");
            return new NewRemoteProbeBleResult(
                Success: true,
                ErrorMessage: null,
                Metadata: metadata,
                GattServices: gattServices,
                AtvvSummary: atvvSummary,
                ParsedAtvvCapabilities: _parsedCapabilities,
                AtvvAudioAttributeHandle: atvvAudioHandle,
                ReportDescriptorHex: reportDescriptorHex);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            log("BLE probe cancelled");
            return new NewRemoteProbeBleResult(false, "探测已取消", metadata, gattServices, atvvSummary, _parsedCapabilities, atvvAudioHandle, reportDescriptorHex);
        }
        catch (OperationCanceledException)
        {
            log("BLE probe finished via timeout");
            if (atvvSummary.ServiceDetected && string.IsNullOrEmpty(atvvSummary.GetCapsResponseHex))
                atvvSummary.ErrorDescription = "get_caps_timeout";
            return new NewRemoteProbeBleResult(true, "蓝牙探测超时，已保留已读取信息", metadata, gattServices, atvvSummary, _parsedCapabilities, atvvAudioHandle, reportDescriptorHex);
        }
        catch (Exception ex)
        {
            log($"BLE probe failed error={ex.Message}");
            return new NewRemoteProbeBleResult(false, ex.Message, metadata, gattServices, atvvSummary, _parsedCapabilities, atvvAudioHandle, reportDescriptorHex);
        }
    }

    private async Task ProbeAtvvCapabilitiesAsync(NewRemoteProbeAtvvSummary summary, Action<string> log, CancellationToken ct)
    {
        if (_atvvControl == null || _atvvTx == null) return;

        var tcs = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        _capsResponseTcs = tcs;

        TypedEventHandler<GattCharacteristic, GattValueChangedEventArgs> handler = (_, args) =>
        {
            if (args.CharacteristicValue == null) return;
            CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out var bytes);
            if (bytes is { Length: > 0 } && bytes[0] == ATVVProtocol.OpcodeCapabilitiesResp)
            {
                tcs.TrySetResult(bytes);
            }
        };

        _atvvControl.ValueChanged += handler;
        try
        {
            await _atvvControl.WriteClientCharacteristicConfigurationDescriptorAsync(
                GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct).ConfigureAwait(false);
            if (_atvvAudio != null)
            {
                try
                {
                    await _atvvAudio.WriteClientCharacteristicConfigurationDescriptorAsync(
                        GattClientCharacteristicConfigurationDescriptorValue.Notify).AsTask(ct).ConfigureAwait(false);
                }
                // 音频通知订阅不上：探测继续走，但语音测试会收不到音频包 —— 要留一行，
                // 否则用户看到「没有声音」却不知道是订阅没开成。
                catch (Exception ex)
                {
                    log($"ATVV audio notify subscribe failed: {ex.Message}");
                }
            }

            byte[] req = ATVVProtocol.BuildGetCapabilities();
            summary.GetCapsRequestHex = NewRemoteProbeAudioStreamStats.FormatHexSpaced(req);
            var writeOpt = WinRtBluetoothManager.SelectWriteOption(_atvvTx.CharacteristicProperties);
            await _atvvTx.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(req), writeOpt).AsTask(ct).ConfigureAwait(false);
            log($"ATVV sent GET_CAPS hex={summary.GetCapsRequestHex}");

            using var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            waitCts.CancelAfter(TimeSpan.FromSeconds(4));
            var completed = await Task.WhenAny(tcs.Task, Task.Delay(Timeout.Infinite, waitCts.Token)).ConfigureAwait(false);
            if (completed == tcs.Task)
            {
                byte[] resp = await tcs.Task.ConfigureAwait(false);
                summary.GetCapsResponseHex = NewRemoteProbeAudioStreamStats.FormatHexSpaced(resp);
                log($"ATVV received CAPS_RESP hex={summary.GetCapsResponseHex}");
                if (ATVVProtocol.ParseCapabilities(resp) is { } caps)
                {
                    _parsedCapabilities = caps;
                    summary.ParsedVersion = $"{caps.Version >> 8}.{caps.Version & 0xFF}";
                    summary.ParsedCodecsHex = $"0x{caps.Codecs:X2}";
                    summary.ParsedInteractionHex = $"0x{caps.Interaction:X2}";
                    summary.ParsedFrameSize = caps.FrameSize;
                    summary.ParsedSampleRateHz = (int)caps.SampleRate;
                }
            }
            else
            {
                summary.ErrorDescription = "get_caps_timeout";
                log("ATVV GET_CAPS timed out");
            }
        }
        catch (Exception ex)
        {
            summary.ErrorDescription = ex.Message;
            log($"ATVV probe error={ex.Message}");
        }
        finally
        {
            _atvvControl.ValueChanged -= handler;
            _capsResponseTcs = null;
        }
    }

    public Task<(bool Started, string? ErrorMessage)> StartHidCaptureAsync(
        NewRemoteProbeHidCandidate candidate,
        nint windowHandle,
        Action<NewRemoteProbeHidEventSample> onHidEvent,
        Action<string> log)
    {
        StopHidCapture(windowHandle);
        _activeHidCandidate = candidate;
        _hidCallback = onHidEvent;
        _hidStartTickMs = Environment.TickCount64;

        int directCount = 0;
        foreach (var col in candidate.Collections)
        {
            if (col.IsKeyboardCollection || col.IsMouseCollection) continue;
            int reportLen = col.InputReportByteLength > 0 ? col.InputReportByteLength : 64;
            var stream = DirectHidStream.TryStart(col, reportLen, (collection, data) =>
            {
                int elapsed = ElapsedSince(_hidStartTickMs);
                int reportId = data.Length > 0 ? data[0] : 0;
                string hex = NewRemoteProbeAudioStreamStats.FormatHexSpaced(data);
                _hidCallback?.Invoke(new NewRemoteProbeHidEventSample(
                    ElapsedMilliseconds: elapsed,
                    Source: "direct_hid",
                    Kind: "report",
                    ReportId: reportId,
                    ByteCount: data.Length,
                    RawHex: hex,
                    UsagePage: collection.UsagePage,
                    Usage: collection.Usage));
            });
            if (stream != null)
            {
                _directStreams.Add(stream);
                directCount++;
            }
        }

        bool rawRegistered = false;
        if (windowHandle != IntPtr.Zero)
        {
            rawRegistered = RegisterRawInputForProbe(windowHandle, candidate);
        }

        log($"HID capture started vid_pid={candidate.VidPidLabel} direct_streams={directCount} raw_input={rawRegistered}");
        return Task.FromResult<(bool, string?)>((directCount > 0 || rawRegistered, null));
    }

    public void ProcessRawInput(nint lParam)
    {
        if (_activeHidCandidate == null || _hidCallback == null || lParam == IntPtr.Zero) return;

        uint dwSize = 0;
        GetRawInputData(lParam, RID_INPUT, IntPtr.Zero, ref dwSize, (uint)Marshal.SizeOf<RAWINPUTHEADER>());
        if (dwSize == 0) return;

        IntPtr buffer = Marshal.AllocHGlobal((int)dwSize);
        try
        {
            if (GetRawInputData(lParam, RID_INPUT, buffer, ref dwSize, (uint)Marshal.SizeOf<RAWINPUTHEADER>()) != dwSize)
                return;

            var header = Marshal.PtrToStructure<RAWINPUTHEADER>(buffer);
            if (header.hDevice == IntPtr.Zero) return;

            string? devicePath = RawInputReceiver.GetDevicePath(header.hDevice);
            if (!MatchesActiveHidCandidate(header.hDevice, devicePath, _activeHidCandidate))
                return;

            int headerSize = Marshal.SizeOf<RAWINPUTHEADER>();
            int elapsed = ElapsedSince(_hidStartTickMs);

            if (header.dwType == RIM_TYPEKEYBOARD)
            {
                if ((int)dwSize < headerSize + Marshal.SizeOf<RAWKEYBOARD>()) return;
                ushort makeCode = (ushort)Marshal.ReadInt16(buffer, headerSize);
                ushort flags = (ushort)Marshal.ReadInt16(buffer, headerSize + 2);
                ushort vkey = (ushort)Marshal.ReadInt16(buffer, headerSize + 6);
                bool isDown = (flags & 1) == 0;
                string keyName = VirtualKeyToName(vkey);
                _hidCallback.Invoke(new NewRemoteProbeHidEventSample(
                    ElapsedMilliseconds: elapsed,
                    Source: "raw_input",
                    Kind: "keyboard",
                    ReportId: 0xFF,
                    VirtualKey: vkey,
                    MakeCode: makeCode,
                    IsKeyDown: isDown,
                    KeyName: keyName));
                return;
            }

            if (header.dwType != RIM_TYPEHID) return;
            int hidHeaderSize = Marshal.SizeOf<RAWHID>();
            int dataOffset = headerSize + hidHeaderSize;
            if ((int)dwSize < dataOffset) return;

            uint dwSizeHid = (uint)Marshal.ReadInt32(buffer, headerSize);
            uint dwCount = (uint)Marshal.ReadInt32(buffer, headerSize + 4);
            ulong totalU = (ulong)dwSizeHid * dwCount;
            if (dwSizeHid == 0 || totalU == 0 || totalU > int.MaxValue || (ulong)dataOffset + totalU > dwSize)
                return;

            int reportSize = (int)dwSizeHid;
            byte[] rawBytes = new byte[(int)totalU];
            Marshal.Copy(IntPtr.Add(buffer, dataOffset), rawBytes, 0, rawBytes.Length);

            for (int offset = 0; offset + reportSize <= rawBytes.Length; offset += reportSize)
            {
                var span = rawBytes.AsSpan(offset, reportSize);
                int reportId = span.Length > 0 ? span[0] : 0;
                string hex = NewRemoteProbeAudioStreamStats.FormatHexSpaced(span);
                _hidCallback.Invoke(new NewRemoteProbeHidEventSample(
                    ElapsedMilliseconds: elapsed,
                    Source: "raw_input",
                    Kind: "report",
                    ReportId: reportId,
                    ByteCount: span.Length,
                    RawHex: hex));
            }
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public void StopHidCapture(nint windowHandle)
    {
        foreach (var stream in _directStreams)
        {
            stream.Dispose();
        }
        _directStreams.Clear();

        if (windowHandle != IntPtr.Zero && _registeredExtraRawUsages.Count > 0)
        {
            var removals = _registeredExtraRawUsages
                .Select(u => new RAWINPUTDEVICE
                {
                    usUsagePage = u.UsagePage,
                    usUsage = u.Usage,
                    dwFlags = RIDEV_REMOVE,
                    hwndTarget = IntPtr.Zero
                })
                .ToArray();
            RegisterRawInputDevices(removals, (uint)removals.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
            _registeredExtraRawUsages.Clear();
        }
        _activeHidCandidate = null;
        _hidCallback = null;
    }

    internal static ushort[] BuildExcludedAudioAttributes(ushort? audioDeclarationHandle)
    {
        if (audioDeclarationHandle is not { } h) return [];
        return h < ushort.MaxValue ? [h, (ushort)(h + 1)] : [h];
    }

    public async Task<NewRemoteProbeEtwStartResult> StartEtwCaptureAsync(
        NewRemoteProbeBleCandidate? bleCandidate,
        ushort? excludedAudioAttributeHandle,
        Action<NewRemoteProbeEtwEvent> onEtwEvent,
        Action<string> log,
        CancellationToken ct = default)
    {
        StopEtwCapture();
        _etwCallback = onEtwEvent;
        _etwStartTickMs = Environment.TickCount64;

        if (!IsAdministrator)
        {
            log("ETW capture requires Administrator privileges");
            return new NewRemoteProbeEtwStartResult(false, null, "需要管理员权限才能启动 BthPort ETW 捕获。");
        }

        Guid marker = Guid.NewGuid();
        ushort[] excluded = BuildExcludedAudioAttributes(excludedAudioAttributeHandle);
        var capture = new NewRemoteProbeEtwCapture();
        capture.EventObserved += packet =>
        {
            _etwCallback?.Invoke(new NewRemoteProbeEtwEvent(
                ElapsedMilliseconds: ElapsedSince(_etwStartTickMs),
                AttributeHandle: packet.AttributeHandle,
                Opcode: packet.Opcode,
                ByteCount: packet.ByteCount,
                ExpectedByteCount: packet.ExpectedByteCount,
                RawHex: packet.RawHex,
                IsRedacted: packet.IsRedacted));
        };

        if (!capture.Start(marker, excluded))
        {
            uint? err = capture.LastStartError;
            capture.Dispose();
            string msg = $"启动 ETW 会话失败 (Win32Error={err?.ToString(CultureInfo.InvariantCulture) ?? "unknown"})";
            log(msg);
            return new NewRemoteProbeEtwStartResult(false, null, msg);
        }

        _etwCapture = capture;
        log("ETW capture started; probing ACL handle...");

        BluetoothLEDevice? device = _probeBleDevice;
        if (device == null && bleCandidate != null)
        {
            try
            {
                device = !string.IsNullOrEmpty(bleCandidate.Id)
                    ? await BluetoothLEDevice.FromIdAsync(bleCandidate.Id).AsTask(ct).ConfigureAwait(false)
                    : (bleCandidate.BluetoothAddress != 0
                        ? await BluetoothLEDevice.FromBluetoothAddressAsync(bleCandidate.BluetoothAddress).AsTask(ct).ConfigureAwait(false)
                        : null);
                _probeBleDevice = device;
            }
            // 设备对象建不起来就让它保持 null：后面的语音测试会走「没有活动连接」那条分支并记一行，
            // 不在这里中断整个探测。
            catch { }
        }

        if (device != null)
        {
            capture.BeginProbe();
            try
            {
                await Task.Delay(150, ct).ConfigureAwait(false);
                var r1 = await device.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
                DisposeGattServices(r1.Services);
                if (capture.BoundHandle == null)
                {
                    await Task.Delay(250, ct).ConfigureAwait(false);
                    var r2 = await device.GetGattServicesForUuidAsync(marker, BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
                    DisposeGattServices(r2.Services);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log($"ETW probe GATT marker query warning: {ex.Message}");
            }
            finally
            {
                capture.EndProbe();
            }
        }

        ushort? bound = capture.BoundHandle;
        log($"ETW capture ready bound_acl={(bound is { } b ? $"0x{b:X4}" : "pending")}");
        return new NewRemoteProbeEtwStartResult(true, bound, null);
    }

    public void StopEtwCapture()
    {
        var capture = _etwCapture;
        _etwCapture = null;
        _etwCallback = null;
        if (capture != null)
        {
            capture.Dispose();
        }
    }

    public bool TryConfigureBthPortRegistry() => BthPortRegistryHelper.TryConfigure();

    public Task<(bool Success, string Message)> RestartBluetoothAdapterAsync() =>
        BluetoothAdapterHelper.RestartBluetoothAdapterAsync();

    public bool RestartAsAdministrator() => BluetoothAdapterHelper.RestartAppAsAdministrator();

    public void OpenBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"Failed to open Windows Bluetooth settings: {ex.Message}", nameof(WindowsNewRemoteProbeBackend));
        }
    }

    public async Task StartVoiceCaptureAsync(
        NewRemoteProbeVoiceTestMode mode,
        Action<NewRemoteProbeVoicePacketEvent> onControlPacket,
        Action<string, byte[]> onAudioPacket,
        Action<string> onHostMicOpenSent,
        Action<byte[]> onObservedControlFrame,
        Action<string> log,
        CancellationToken ct = default)
    {
        await DetachVoiceHandlersAsync().ConfigureAwait(false);

        _activeVoiceMode = mode;
        _voiceControlCallback = onControlPacket;
        _voiceAudioCallback = onAudioPacket;
        _voiceHostMicOpenCallback = onHostMicOpenSent;
        _voiceObservedFrameCallback = onObservedControlFrame;
        _voiceLogCallback = log;
        _voiceStartTickMs = Environment.TickCount64;

        if (_probeBleDevice == null || _probeBleDevice.ConnectionStatus != BluetoothConnectionStatus.Connected)
        {
            log("VOICE trace running without active BLE connection");
            return;
        }

        _voiceValueHandler = OnVoiceCharacteristicValueChanged;

        if (_atvvControl != null || _atvvAudio != null)
        {
            if (_atvvControl != null) await SubscribeVoiceCharacteristicAsync(_atvvControl, ct).ConfigureAwait(false);
            if (_atvvAudio != null) await SubscribeVoiceCharacteristicAsync(_atvvAudio, ct).ConfigureAwait(false);
        }
        else
        {
            foreach (var service in _retainedServices)
            {
                string shortUuid = FormatShortOrFullUuid(service.Uuid);
                if (StandardSkipVoiceServiceUuids.Contains(shortUuid)) continue;
                try
                {
                    var chars = await service.GetCharacteristicsAsync(BluetoothCacheMode.Cached).AsTask(ct).ConfigureAwait(false);
                    foreach (var ch in chars.Characteristics)
                    {
                        if (ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify) ||
                            ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Indicate))
                        {
                            await SubscribeVoiceCharacteristicAsync(ch, ct).ConfigureAwait(false);
                        }
                    }
                }
                // 单个服务读不出特征就跳过它，其余服务照常订阅 —— 探测不该因为其中一个服务失败而整个停摆。
                catch { }
            }
        }

        if (mode == NewRemoteProbeVoiceTestMode.HostInitiatedMicOpen && _atvvTx != null)
        {
            ushort version = _parsedCapabilities?.Version ?? 0x0100;
            byte codec = _parsedCapabilities?.SelectedCodec ?? 0x02;
            byte[] openCmd = ATVVProtocol.BuildMicrophoneOpen(version, codec);
            var writeOpt = WinRtBluetoothManager.SelectWriteOption(_atvvTx.CharacteristicProperties);
            await _atvvTx.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(openCmd), writeOpt).AsTask(ct).ConfigureAwait(false);
            _voiceHostMicOpenCallback?.Invoke("host_initiated_directly");
            _voiceControlCallback?.Invoke(new NewRemoteProbeVoicePacketEvent(
                ElapsedMilliseconds: ElapsedSince(_voiceStartTickMs),
                Direction: "tx",
                CharacteristicUuid: FormatShortOrFullUuid(_atvvTx.Uuid),
                ByteCount: openCmd.Length,
                PayloadHex: NewRemoteProbeAudioStreamStats.FormatHexSpaced(openCmd)));
            log($"VOICE host_initiated sent MIC_OPEN version=0x{version:X4}");
        }
    }

    public async Task StopVoiceCaptureAsync(
        bool shouldSendMicClose,
        byte sessionId,
        Action<NewRemoteProbeVoicePacketEvent> onControlPacket,
        Action<string> log)
    {
        if (shouldSendMicClose && _atvvTx != null &&
            _probeBleDevice is { ConnectionStatus: BluetoothConnectionStatus.Connected })
        {
            try
            {
                ushort version = _parsedCapabilities?.Version ?? 0x0100;
                byte[] closeCmd = ATVVProtocol.BuildMicrophoneClose(sessionId, version);
                var writeOpt = WinRtBluetoothManager.SelectWriteOption(_atvvTx.CharacteristicProperties);
                await _atvvTx.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(closeCmd), writeOpt).AsTask().ConfigureAwait(false);
                onControlPacket(new NewRemoteProbeVoicePacketEvent(
                    ElapsedMilliseconds: ElapsedSince(_voiceStartTickMs),
                    Direction: "tx",
                    CharacteristicUuid: FormatShortOrFullUuid(_atvvTx.Uuid),
                    ByteCount: closeCmd.Length,
                    PayloadHex: NewRemoteProbeAudioStreamStats.FormatHexSpaced(closeCmd)));
            }
            catch (Exception ex)
            {
                log($"VOICE MIC_CLOSE write failed: {ex.Message}");
            }
        }

        await DetachVoiceHandlersAsync().ConfigureAwait(false);
        _activeVoiceMode = null;
        _voiceControlCallback = null;
        _voiceAudioCallback = null;
        _voiceHostMicOpenCallback = null;
        _voiceObservedFrameCallback = null;
        _voiceLogCallback = null;
    }

    private async Task SubscribeVoiceCharacteristicAsync(GattCharacteristic ch, CancellationToken ct)
    {
        if (_voiceValueHandler == null) return;
        ch.ValueChanged += _voiceValueHandler;
        _voiceSubscribedCharacteristics.Add(ch);
        try
        {
            var descriptor = ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify)
                ? GattClientCharacteristicConfigurationDescriptorValue.Notify
                : GattClientCharacteristicConfigurationDescriptorValue.Indicate;
            await ch.WriteClientCharacteristicConfigurationDescriptorAsync(descriptor).AsTask(ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _voiceLogCallback?.Invoke($"VOICE CCCD subscribe failed uuid={FormatShortOrFullUuid(ch.Uuid)} error={ex.Message}");
        }
    }

    private Task DetachVoiceHandlersAsync()
    {
        if (_voiceValueHandler != null)
        {
            foreach (var ch in _voiceSubscribedCharacteristics)
            {
                try { ch.ValueChanged -= _voiceValueHandler; } catch { /* 清理路径：失败可忽略 */ }
            }
        }
        _voiceSubscribedCharacteristics.Clear();
        _voiceValueHandler = null;
        return Task.CompletedTask;
    }

    private void OnVoiceCharacteristicValueChanged(GattCharacteristic sender, GattValueChangedEventArgs args)
    {
        if (_activeVoiceMode is not { } mode || args.CharacteristicValue == null) return;
        CryptographicBuffer.CopyToByteArray(args.CharacteristicValue, out var bytes);
        if (bytes == null || bytes.Length == 0) return;

        string fullUuid = sender.Uuid.ToString().ToUpperInvariant();
        string shortUuid = FormatShortOrFullUuid(sender.Uuid);
        int elapsed = ElapsedSince(_voiceStartTickMs);

        var classification = NewRemoteProbeVoiceNotificationClassifier.Classify(fullUuid);
        switch (classification)
        {
            case NewRemoteProbeVoiceNotificationClassification.AtvvAudio:
                _voiceAudioCallback?.Invoke(shortUuid, bytes);
                break;

            case NewRemoteProbeVoiceNotificationClassification.AtvvControl:
                _voiceControlCallback?.Invoke(new NewRemoteProbeVoicePacketEvent(
                    ElapsedMilliseconds: elapsed,
                    Direction: "rx",
                    CharacteristicUuid: shortUuid,
                    ByteCount: bytes.Length,
                    PayloadHex: NewRemoteProbeAudioStreamStats.FormatHexSpaced(bytes),
                    Classification: classification.ToLogValue()));
                _voiceObservedFrameCallback?.Invoke(bytes);

                if (mode != NewRemoteProbeVoiceTestMode.HostInitiatedMicOpen &&
                    bytes[0] == ATVVProtocol.OpcodeStartSearch &&
                    _atvvTx != null)
                {
                    _ = SendMicOpenOnStartSearchAsync();
                }
                break;

            case NewRemoteProbeVoiceNotificationClassification.UnknownCharacteristicNotify:
                // Never record raw payload bytes from unknown characteristics during voice tests.
                _voiceControlCallback?.Invoke(new NewRemoteProbeVoicePacketEvent(
                    ElapsedMilliseconds: elapsed,
                    Direction: "rx",
                    CharacteristicUuid: shortUuid,
                    ByteCount: bytes.Length,
                    PayloadHex: null,
                    Classification: classification.ToLogValue()));
                break;
        }
    }

    private async Task SendMicOpenOnStartSearchAsync()
    {
        if (_atvvTx == null || _probeBleDevice is not { ConnectionStatus: BluetoothConnectionStatus.Connected }) return;
        try
        {
            ushort version = _parsedCapabilities?.Version ?? 0x0100;
            byte codec = _parsedCapabilities?.SelectedCodec ?? 0x02;
            byte[] openCmd = ATVVProtocol.BuildMicrophoneOpen(version, codec);
            var writeOpt = WinRtBluetoothManager.SelectWriteOption(_atvvTx.CharacteristicProperties);
            await _atvvTx.WriteValueAsync(CryptographicBuffer.CreateFromByteArray(openCmd), writeOpt).AsTask().ConfigureAwait(false);
            _voiceHostMicOpenCallback?.Invoke("on_0x08_start_search");
            _voiceControlCallback?.Invoke(new NewRemoteProbeVoicePacketEvent(
                ElapsedMilliseconds: ElapsedSince(_voiceStartTickMs),
                Direction: "tx",
                CharacteristicUuid: FormatShortOrFullUuid(_atvvTx.Uuid),
                ByteCount: openCmd.Length,
                PayloadHex: NewRemoteProbeAudioStreamStats.FormatHexSpaced(openCmd)));
        }
        catch (Exception ex)
        {
            _voiceLogCallback?.Invoke($"VOICE MIC_OPEN on 0x08 failed: {ex.Message}");
        }
    }

    public void StopAll()
    {
        StopEtwCapture();
        StopHidCapture(IntPtr.Zero);
        _ = DetachVoiceHandlersAsync();
        ReleaseBleResources();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopAll();
    }

    private void ReleaseBleResources()
    {
        _capsResponseTcs?.TrySetCanceled();
        _capsResponseTcs = null;
        _atvvTx = null;
        _atvvAudio = null;
        _atvvControl = null;
        _parsedCapabilities = null;

        foreach (var ch in _voiceSubscribedCharacteristics)
        {
            if (_voiceValueHandler != null)
            {
                try { ch.ValueChanged -= _voiceValueHandler; } catch { /* 清理路径：失败可忽略 */ }
            }
        }
        _voiceSubscribedCharacteristics.Clear();
        _voiceValueHandler = null;

        foreach (var service in _retainedServices)
        {
            try { service.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
        }
        _retainedServices.Clear();

        try { _probeGattSession?.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
        _probeGattSession = null;

        try { _probeBleDevice?.Dispose(); } catch { }
        _probeBleDevice = null;
    }

    private static async Task<byte[]?> TryReadCharacteristicBytesAsync(GattCharacteristic ch, CancellationToken ct)
    {
        try
        {
            var result = await ch.ReadValueAsync(BluetoothCacheMode.Uncached).AsTask(ct).ConfigureAwait(false);
            if (result.Status != GattCommunicationStatus.Success || result.Value == null) return null;
            CryptographicBuffer.CopyToByteArray(result.Value, out var bytes);
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private static void ApplyDisMetadata(
        string uuid,
        byte[] bytes,
        string? utf8,
        string hex,
        NewRemoteProbeDeviceMetadata metadata)
    {
        switch (uuid.ToUpperInvariant())
        {
            case "2A29": metadata.ManufacturerName = utf8; break;
            case "2A24": metadata.ModelNumber = utf8; break;
            case "2A26": metadata.FirmwareRevision = utf8; break;
            case "2A27": metadata.HardwareRevision = utf8; break;
            case "2A28": metadata.SoftwareRevision = utf8; break;
            case "2A50":
                metadata.PnpIdRawHex = hex;
                if (RemoteDeviceInformation.DecodePnpId(bytes) is { } pnp)
                {
                    metadata.PnpVid = pnp.VendorId.ToString("X4", CultureInfo.InvariantCulture);
                    metadata.PnpPid = pnp.ProductId.ToString("X4", CultureInfo.InvariantCulture);
                }
                if (RemoteDeviceInformation.DecodePnpProductVersion(bytes) is { } ver)
                {
                    metadata.PnpProductVersion = $"0x{ver:X4}";
                }
                break;
            case "2A19":
                if (bytes.Length > 0) metadata.BatteryLevelPercent = bytes[0];
                break;
        }
    }

    private static string FormatShortOrFullUuid(Guid uuid)
    {
        string str = uuid.ToString().ToUpperInvariant();
        if (str.StartsWith("0000", StringComparison.Ordinal) &&
            str.EndsWith("-0000-1000-8000-00805F9B34FB", StringComparison.Ordinal))
        {
            return str.Substring(4, 4);
        }
        return str;
    }

    private static IReadOnlyList<string> GetPropertyNames(GattCharacteristicProperties props)
    {
        var list = new List<string>();
        if (props.HasFlag(GattCharacteristicProperties.Read)) list.Add("read");
        if (props.HasFlag(GattCharacteristicProperties.Write)) list.Add("write");
        if (props.HasFlag(GattCharacteristicProperties.WriteWithoutResponse)) list.Add("writeNoResp");
        if (props.HasFlag(GattCharacteristicProperties.Notify)) list.Add("notify");
        if (props.HasFlag(GattCharacteristicProperties.Indicate)) list.Add("indicate");
        return list.Count == 0 ? ["none"] : list;
    }

    private static void DisposeGattServices(IEnumerable<GattDeviceService> services)
    {
        foreach (var service in services)
        {
            try { service.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
        }
    }

    private static ulong ParseBluetoothAddressString(string value)
    {
        string hex = value.Replace(":", string.Empty, StringComparison.Ordinal)
                          .Replace("-", string.Empty, StringComparison.Ordinal)
                          .Trim();
        return ulong.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong addr) ? addr : 0;
    }

    private static int ElapsedSince(long startTickMs) =>
        (int)Math.Max(0, Environment.TickCount64 - startTickMs);

    private bool RegisterRawInputForProbe(nint hwnd, NewRemoteProbeHidCandidate candidate)
    {
        var usages = new HashSet<(ushort UsagePage, ushort Usage)>
        {
            (0x0C, 0x01), // Consumer Control
            (0x01, 0x06), // Keyboard
            (0x01, 0x80), // System Control
        };
        foreach (var col in candidate.Collections)
        {
            if (col.IsMouseCollection || col.UsagePage == 0 || col.Usage == 0) continue;
            usages.Add((col.UsagePage, col.Usage));
        }

        _registeredExtraRawUsages.Clear();
        var devices = usages.Select(u =>
        {
            if (u is not (0x0C, 0x01) and not (0x01, 0x06))
                _registeredExtraRawUsages.Add(u);
            return new RAWINPUTDEVICE
            {
                usUsagePage = u.UsagePage,
                usUsage = u.Usage,
                dwFlags = RIDEV_INPUTSINK,
                hwndTarget = hwnd
            };
        }).ToArray();

        return RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf<RAWINPUTDEVICE>());
    }

    private static bool MatchesActiveHidCandidate(nint hDevice, string? devicePath, NewRemoteProbeHidCandidate candidate)
    {
        if (!string.IsNullOrEmpty(devicePath))
        {
            if (candidate.Collections.Any(c => string.Equals(c.Path, devicePath, StringComparison.OrdinalIgnoreCase)))
                return true;

            if (candidate.BluetoothAddress != 0)
            {
                string addrHex = candidate.BluetoothAddress.ToString("X12", CultureInfo.InvariantCulture);
                if (devicePath.Contains(addrHex, StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            if (candidate.ContainerId is { } targetContainer && targetContainer != Guid.Empty)
            {
                Guid? pathContainer = RawInputReceiver.GetDeviceContainerId(devicePath);
                if (pathContainer.HasValue)
                    return pathContainer.Value == targetContainer;
            }

            if (HidDeviceReader.IsBluetoothHidPath(devicePath, out _) &&
                candidate.VendorId != 0 &&
                HidDeviceReader.PathMatchesVendorId(devicePath.ToUpperInvariant(), candidate.VendorId))
            {
                return true;
            }
        }

        if (candidate.VendorId != 0 &&
            RawInputReceiver.GetHidDeviceInfo(hDevice, out uint vid, out uint pid) &&
            vid == candidate.VendorId &&
            (candidate.ProductId == 0 || pid == candidate.ProductId))
        {
            return true;
        }

        return false;
    }

    private static string VirtualKeyToName(ushort vkey)
    {
        return vkey switch
        {
            0x08 => "Back",
            0x09 => "Tab",
            0x0D => "Enter",
            0x1B => "Escape",
            0x20 => "Space",
            0x21 => "PageUp",
            0x22 => "PageDown",
            0x23 => "End",
            0x24 => "Home",
            0x25 => "Left",
            0x26 => "Up",
            0x27 => "Right",
            0x28 => "Down",
            0x2E => "Delete",
            0x5D => "Apps",
            0x74 => "F5",
            0xAD => "VolumeMute",
            0xAE => "VolumeDown",
            0xAF => "VolumeUp",
            0xB0 => "MediaNextTrack",
            0xB1 => "MediaPreviousTrack",
            0xB2 => "MediaStop",
            0xB3 => "MediaPlayPause",
            _ => vkey is >= 0x30 and <= 0x5A ? ((char)vkey).ToString() : $"VK_{vkey:X2}"
        };
    }

    private sealed class HidGroupBuilder
    {
        private readonly string _id;
        private string _name;
        private readonly ushort _vendorId;
        private readonly ushort _productId;
        private ushort? _versionNumber;
        private ulong _bluetoothAddress;
        private Guid? _containerId;
        private string _transport;
        public List<NewRemoteProbeHidCollection> Collections { get; } = [];

        public HidGroupBuilder(
            string id, string name, ushort vendorId, ushort productId,
            ushort? versionNumber, ulong bluetoothAddress, Guid? containerId, string transport)
        {
            _id = id;
            _name = name;
            _vendorId = vendorId;
            _productId = productId;
            _versionNumber = versionNumber;
            _bluetoothAddress = bluetoothAddress;
            _containerId = containerId;
            _transport = transport;
        }

        public void MergeMetadata(string? productName, ushort? version, ulong addr, Guid? containerId, string transport)
        {
            if (!string.IsNullOrWhiteSpace(productName) && _name.StartsWith("HID ", StringComparison.Ordinal))
                _name = productName;
            _versionNumber ??= version;
            if (_bluetoothAddress == 0 && addr != 0) _bluetoothAddress = addr;
            _containerId ??= containerId;
            if (string.IsNullOrEmpty(_transport)) _transport = transport;
        }

        public NewRemoteProbeHidCandidate Build() => new(
            Id: _id,
            Name: _name,
            VendorId: _vendorId,
            ProductId: _productId,
            VersionNumber: _versionNumber,
            BluetoothAddress: _bluetoothAddress,
            ContainerId: _containerId,
            Transport: _transport,
            Collections: Collections);
    }

    private sealed class DirectHidStream : IDisposable
    {
        private readonly SafeFileHandle _handle;
        private readonly CancellationTokenSource _cts = new();

        private DirectHidStream(SafeFileHandle handle, NewRemoteProbeHidCollection collection, int reportLength, Action<NewRemoteProbeHidCollection, byte[]> onReport)
        {
            _handle = handle;
            _ = Task.Run(() => ReadLoopAsync(collection, reportLength, onReport));
        }

        public static DirectHidStream? TryStart(
            NewRemoteProbeHidCollection collection,
            int reportLength,
            Action<NewRemoteProbeHidCollection, byte[]> onReport)
        {
            try
            {
                var handle = CreateFile(
                    collection.Path,
                    GENERIC_READ,
                    FILE_SHARE_READ | FILE_SHARE_WRITE,
                    IntPtr.Zero,
                    OPEN_EXISTING,
                    FILE_FLAG_OVERLAPPED,
                    IntPtr.Zero);
                if (handle.IsInvalid)
                {
                    handle.Dispose();
                    return null;
                }
                return new DirectHidStream(handle, collection, reportLength, onReport);
            }
            catch
            {
                return null;
            }
        }

        private async Task ReadLoopAsync(NewRemoteProbeHidCollection collection, int reportLength, Action<NewRemoteProbeHidCollection, byte[]> onReport)
        {
            try
            {
                using var stream = new System.IO.FileStream(_handle, System.IO.FileAccess.Read, bufferSize: 1, isAsync: true);
                byte[] buffer = new byte[Math.Max(1, reportLength)];
                while (!_cts.IsCancellationRequested)
                {
                    int read = await stream.ReadAsync(buffer.AsMemory(), _cts.Token).ConfigureAwait(false);
                    if (_cts.IsCancellationRequested || read <= 0) break;
                    onReport(collection, buffer.AsSpan(0, read).ToArray());
                }
            }
            catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
            // 取消之外的中断（设备被拔掉、句柄失效等）就结束读循环，回收走 Dispose；
            // 收到过多少条报告已经记在收集结果里，不在这里另报。
            catch { }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
            try { _handle.Dispose(); } catch { }
            try { _cts.Dispose(); } catch { }
        }
    }

    #region Win32 RawInput / File P/Invoke

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    private const int RID_INPUT = 0x10000003;
    private const int RIDEV_INPUTSINK = 0x00000100;
    private const int RIDEV_REMOVE = 0x00000001;
    private const uint RIM_TYPEKEYBOARD = 1;
    private const uint RIM_TYPEHID = 2;

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTDEVICE
    {
        public ushort usUsagePage;
        public ushort usUsage;
        public uint dwFlags;
        public IntPtr hwndTarget;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWINPUTHEADER
    {
        public uint dwType;
        public uint dwSize;
        public IntPtr hDevice;
        public IntPtr wParam;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWHID
    {
        public uint dwSizeHid;
        public uint dwCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RAWKEYBOARD
    {
        public ushort MakeCode;
        public ushort Flags;
        public ushort Reserved;
        public ushort VKey;
        public uint Message;
        public uint ExtraInformation;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(
        [In] RAWINPUTDEVICE[] pRawInputDevices,
        uint uiNumDevices,
        uint cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetRawInputData(
        IntPtr hRawInput,
        uint uiCommand,
        IntPtr pData,
        ref uint pcbSize,
        uint cbSizeHeader);

    #endregion
}
