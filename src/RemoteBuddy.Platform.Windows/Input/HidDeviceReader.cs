// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Core.Models;
using RemoteBuddy.Core.Protocols;

namespace RemoteBuddy.Platform.Windows.Input;

public sealed record HidDeviceInfo(string Path, ushort UsagePage, ushort Usage, int InputReportByteLength)
{
    public ushort? VendorId { get; init; }
    public ushort? ProductId { get; init; }
    public ushort? VersionNumber { get; init; }
    public ushort OutputReportByteLength { get; init; }
    public ushort FeatureReportByteLength { get; init; }
    public string? ProductName { get; init; }
}

public sealed class HidDeviceReader : IDisposable
{
    private static readonly Guid HidClassGuid = new("4d1e55b2-f16f-11cf-88cb-001111000030");

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ = 0x00000001;
    private const uint FILE_SHARE_WRITE = 0x00000002;
    private const uint OPEN_EXISTING = 3;
    private const uint FILE_FLAG_OVERLAPPED = 0x40000000;

    [StructLayout(LayoutKind.Sequential)]
    private struct HIDD_ATTRIBUTES
    {
        public uint Size;
        public ushort VendorID;
        public ushort ProductID;
        public ushort VersionNumber;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct HIDP_CAPS
    {
        public ushort Usage;
        public ushort UsagePage;
        public ushort InputReportByteLength;
        public ushort OutputReportByteLength;
        public ushort FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 17)]
        public ushort[] Reserved;
        public ushort NumberLinkCollectionNodes;
        public ushort NumberInputButtonCaps;
        public ushort NumberInputValueCaps;
        public ushort NumberInputDataIndices;
        public ushort NumberOutputButtonCaps;
        public ushort NumberOutputValueCaps;
        public ushort NumberOutputDataIndices;
        public ushort NumberFeatureButtonCaps;
        public ushort NumberFeatureValueCaps;
        public ushort NumberFeatureDataIndices;
    }

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern SafeFileHandle CreateFile(
        string lpFileName, uint dwDesiredAccess, uint dwShareMode,
        IntPtr lpSecurityAttributes, uint dwCreationDisposition,
        uint dwFlagsAndAttributes, IntPtr hTemplateFile);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid ClassGuid, IntPtr Enumerator, IntPtr hwndParent, uint Flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr DeviceInfoSet, IntPtr DeviceInfoData, ref Guid InterfaceClassGuid, uint MemberIndex, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData);

    [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr DeviceInfoSet, ref SP_DEVICE_INTERFACE_DATA DeviceInterfaceData, IntPtr DeviceInterfaceDetailData, uint DeviceInterfaceDetailDataSize, ref uint RequiredSize, IntPtr DeviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr DeviceInfoSet);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle HidDeviceObject, out IntPtr PreparsedData);

    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetAttributes(SafeFileHandle HidDeviceObject, ref HIDD_ATTRIBUTES Attributes);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern bool HidD_FreePreparsedData(IntPtr PreparsedData);

    [DllImport("hid.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetProductString(SafeFileHandle HidDeviceObject, IntPtr Buffer, uint BufferLength);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetCaps(IntPtr PreparsedData, out HIDP_CAPS Capabilities);

    [DllImport("hid.dll", SetLastError = true)]
    private static extern int HidP_GetUsages(
        int ReportType,
        ushort UsagePage,
        ushort LinkCollection,
        [Out] ushort[] UsageList,
        ref uint UsageLength,
        IntPtr PreparsedData,
        IntPtr Report,
        uint ReportLength);

    public event Action<RemoteButton, bool>? ButtonEvent;
    public event Action? ReadEnded;

    private SafeFileHandle? _handle;
    private CancellationTokenSource? _cts;
    private Task? _readTask;
    private readonly HashSet<RemoteButton> _pressedButtons = new();
    private readonly object _lock = new();

    public bool IsRunning => _handle != null && !_handle.IsClosed && !_handle.IsInvalid && _readTask != null && !_readTask.IsCompleted;
    public string? ActivePath { get; private set; }
    public HidDeviceInfo? ActiveDeviceInfo { get; private set; }

    public static List<string> EnumerateHidDevicePaths()
    {
        var result = new List<string>();
        Guid hidGuid = HidClassGuid;
        IntPtr hDevInfo = SetupDiGetClassDevs(ref hidGuid, IntPtr.Zero, IntPtr.Zero, 0x12 /* DIGCF_PRESENT | DIGCF_DEVICEINTERFACE */);
        if (hDevInfo == (IntPtr)(-1)) return result;

        try
        {
            var ifData = new SP_DEVICE_INTERFACE_DATA();
            ifData.cbSize = (uint)Marshal.SizeOf(ifData);

            uint index = 0;
            while (SetupDiEnumDeviceInterfaces(hDevInfo, IntPtr.Zero, ref hidGuid, index++, ref ifData))
            {
                uint reqSize = 0;
                SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, IntPtr.Zero, 0, ref reqSize, IntPtr.Zero);
                if (reqSize > 0)
                {
                    IntPtr detail = Marshal.AllocHGlobal((int)reqSize);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 4 + Marshal.SystemDefaultCharSize);
                        if (SetupDiGetDeviceInterfaceDetail(hDevInfo, ref ifData, detail, reqSize, ref reqSize, IntPtr.Zero))
                        {
                            IntPtr pPath = IntPtr.Add(detail, 4);
                            string? path = Marshal.PtrToStringAuto(pPath);
                            if (!string.IsNullOrEmpty(path))
                            {
                                result.Add(path);
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detail);
                    }
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(hDevInfo);
        }

        return result;
    }

    public static HidDeviceInfo? QueryDeviceInfo(string path)
    {
        try
        {
            using var handle = CreateFile(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (handle.IsInvalid) return null;

            if (HidD_GetPreparsedData(handle, out IntPtr pData))
            {
                try
                {
                    if (HidP_GetCaps(pData, out HIDP_CAPS caps) >= 0)
                    {
                        var attributes = new HIDD_ATTRIBUTES { Size = (uint)Marshal.SizeOf<HIDD_ATTRIBUTES>() };
                        bool hasAttributes = HidD_GetAttributes(handle, ref attributes);
                        string? productName = ReadProductString(handle);
                        return new HidDeviceInfo(path, caps.UsagePage, caps.Usage, caps.InputReportByteLength)
                        {
                            VendorId = hasAttributes ? attributes.VendorID : null,
                            ProductId = hasAttributes ? attributes.ProductID : null,
                            VersionNumber = hasAttributes ? attributes.VersionNumber : null,
                            OutputReportByteLength = caps.OutputReportByteLength,
                            FeatureReportByteLength = caps.FeatureReportByteLength,
                            ProductName = productName
                        };
                    }
                }
                finally
                {
                    HidD_FreePreparsedData(pData);
                }
            }
        }
        catch (Exception ex)
        {
            AppLogger.Debug($"Failed to query HID device info for '{path}': {ex.Message}", "HidDeviceReader");
        }
        return null;
    }

    private static string? ReadProductString(SafeFileHandle handle)
    {
        const uint byteLength = 512;
        IntPtr buffer = Marshal.AllocHGlobal((int)byteLength);
        try
        {
            Marshal.WriteInt16(buffer, 0);
            if (!HidD_GetProductString(handle, buffer, byteLength)) return null;
            string? value = Marshal.PtrToStringUni(buffer)?.Trim('\0', ' ', '\t', '\r', '\n');
            return string.IsNullOrEmpty(value) ? null : value;
        }
        catch
        {
            return null;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    internal static bool IsBluetoothHidPath(string path, out string transport)
    {
        transport = string.Empty;
        if (string.IsNullOrWhiteSpace(path)) return false;
        string upper = path.ToUpperInvariant();
        if (upper.Contains("00001812-0000-1000-8000-00805F9B34FB") || upper.Contains("BTHLEDEVICE"))
        {
            transport = "Bluetooth Low Energy";
            return true;
        }
        if (upper.Contains("00001124-0000-1000-8000-00805F9B34FB"))
        {
            transport = "Bluetooth Classic";
            return true;
        }
        if (upper.Contains("BTHENUM"))
        {
            transport = "Bluetooth";
            return true;
        }
        return false;
    }

    internal static ulong TryExtractBluetoothAddressFromHidPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return 0;
        foreach (string segment in path.Split(['#', '_', '&', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment.Length == 12 && IsHex12(segment) &&
                ulong.TryParse(segment, System.Globalization.NumberStyles.HexNumber, null, out ulong parsed) &&
                parsed != 0)
            {
                return parsed;
            }
        }
        return 0;
    }

    private static bool IsHex12(string value)
    {
        for (int i = 0; i < value.Length; i++)
        {
            char c = value[i];
            bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
            if (!isHex) return false;
        }
        return true;
    }

    public static bool PathMatchesVendorId(string pathUpper, ushort vendorId)
    {
        if (vendorId == 0) return false;
        string v = vendorId.ToString("X4");
        return pathUpper.Contains($"VID&0001{v}") ||
               pathUpper.Contains($"VID&0002{v}") ||
               pathUpper.Contains($"VID&01{v}") ||
               pathUpper.Contains($"VID&02{v}") ||
               pathUpper.Contains($"VID_{v}");
    }

    public static HidDeviceInfo? FindBestDevice(ulong bluetoothAddress, ushort vendorId = 0)
    {
        string addrHex = bluetoothAddress != 0 ? bluetoothAddress.ToString("X12").ToUpperInvariant() : string.Empty;

        var paths = EnumerateHidDevicePaths();
        var matching = new List<HidDeviceInfo>();
        foreach (var p in paths)
        {
            string upper = p.ToUpperInvariant();
            bool match = (!string.IsNullOrEmpty(addrHex) && upper.Contains(addrHex, StringComparison.OrdinalIgnoreCase))
                || PathMatchesVendorId(upper, vendorId);

            if (match)
            {
                var info = QueryDeviceInfo(p);
                if (info != null)
                {
                    matching.Add(info);
                }
            }
        }

        if (matching.Count == 0) return null;

        // Prioritize Consumer Control (0x000C, 0x0001) over mouse or generic TLCs
        var consumer = matching.FirstOrDefault(m => m.UsagePage == 0x000C && m.Usage == 0x0001);
        if (consumer != null) return consumer;

        // Then Keyboard (0x0001, 0x0006)
        var keyboard = matching.FirstOrDefault(m => m.UsagePage == 0x0001 && m.Usage == 0x0006);
        if (keyboard != null) return keyboard;

        return matching[0];
    }

    public static string? FindDevicePath(ulong bluetoothAddress, ushort vendorId = 0)
    {
        return FindBestDevice(bluetoothAddress, vendorId)?.Path;
    }

    public bool Start(string path, int reportLength = 0, RemoteModelType modelType = RemoteModelType.Unknown,
        HidDeviceInfo? deviceInfo = null)
    {
        Stop();

        try
        {
            var info = deviceInfo ?? QueryDeviceInfo(path);
            ActiveDeviceInfo = info;
            int effectiveReportLen = reportLength > 0
                ? reportLength
                : (info != null && info.InputReportByteLength > 0 ? info.InputReportByteLength : 64);

            var handle = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);

            if (handle.IsInvalid)
            {
                int err = Marshal.GetLastWin32Error();
                AppLogger.Warn($"HidDeviceReader: Failed to open '{path}', Win32Error={err}", "HidDeviceReader");
                handle.Dispose();
                return false;
            }

            _handle = handle;
            _cts = new CancellationTokenSource();
            ActivePath = path;

            var ct = _cts.Token;
            bool? keyboardCollection = info is null ? null : info.UsagePage == 1 && info.Usage == 6;
            _readTask = Task.Run(() => ReadLoopAsync(handle, path, effectiveReportLen, modelType, keyboardCollection, ct), ct);
            string collection = info is null ? "unknown" : $"0x{info.UsagePage:X4}/0x{info.Usage:X4}";
            AppLogger.Info($"HidDeviceReader started successfully for: {path} (ReportLen={effectiveReportLen}, Model={modelType}, Collection={collection})", "HidDeviceReader");
            return true;
        }
        catch (Exception ex)
        {
            AppLogger.Error($"HidDeviceReader exception starting for '{path}'", ex, "HidDeviceReader");
            Stop();
            return false;
        }
    }

    public bool StartForRemote(ulong bluetoothAddress, ushort vendorId = 0, RemoteModelType modelType = RemoteModelType.Unknown)
    {
        var best = FindBestDevice(bluetoothAddress, vendorId);
        if (best == null)
        {
            AppLogger.Warn($"HidDeviceReader: No matching HID device path found for address 0x{bluetoothAddress:X12}", "HidDeviceReader");
            return false;
        }
        return Start(best.Path, best.InputReportByteLength, modelType, best);
    }

    /// <summary>
    /// 读取循环。断线自己重开，不把整个读取器终结掉。
    /// 遥控器一休眠，Windows 就把 BLE HID 句柄判成「设备没连接」（1167），旧逻辑直接结束
    /// 读取、上层拆掉读取器，之后普通按键全收不到。
    /// </summary>
    private async Task ReadLoopAsync(SafeFileHandle handle, string path, int reportLength, RemoteModelType modelType, bool? keyboardCollection, CancellationToken cancellationToken)
    {
        const int maxReopenAttempts = 20;
        SafeFileHandle current = handle;

        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await PumpAsync(current, path, reportLength, modelType, keyboardCollection, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) break;

                bool reopened = false;
                int attempts = 0;
                while (!cancellationToken.IsCancellationRequested && attempts < maxReopenAttempts)
                {
                    attempts++;
                    try
                    {
                        // 退避 300ms → 2s，给设备枚举留出时间，又不至于让按键等太久。
                        await Task.Delay(Math.Min(300 * attempts, 2000), cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }

                    var newHandle = CreateFile(path, GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE,
                        IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_OVERLAPPED, IntPtr.Zero);
                    if (newHandle.IsInvalid)
                    {
                        newHandle.Dispose();
                        continue;
                    }

                    try { current.Dispose(); } catch { /* 清理路径：失败可忽略 */ }
                    lock (_lock)
                    {
                        // Stop() 可能在这期间把读取器关掉了 —— 那就别再把句柄挂回去。
                        if (_cts == null)
                        {
                            newHandle.Dispose();
                            return;
                        }
                        _handle = newHandle;
                    }
                    current = newHandle;
                    reopened = true;
                    AppLogger.Info($"HidDeviceReader 已重新接上设备（第 {attempts} 次重试）：model={modelType}, path={path}", "HidDeviceReader");
                    break;
                }

                if (!reopened)
                {
                    AppLogger.Warn($"HidDeviceReader 重开失败，放弃这条通道：model={modelType}, attempts={attempts}, path={path}", "HidDeviceReader");
                    break;
                }
            }
        }
        finally
        {
            if (!cancellationToken.IsCancellationRequested) ReadEnded?.Invoke();
        }
    }

    /// <summary>
    /// 读一段连续的输入报告，直到断开或取消。异常在这里消化掉，交给外层决定是否重开。
    /// </summary>
    private async Task PumpAsync(SafeFileHandle handle, string path, int reportLength, RemoteModelType modelType, bool? keyboardCollection, CancellationToken cancellationToken)
    {
        try
        {
            // Keep the report buffer pinned until the OS completes the overlapped read.
            // Disable stream buffering so each read requests one HID report.
            using var stream = new FileStream(handle, FileAccess.Read, bufferSize: 1, isAsync: true);
            byte[] buffer = new byte[reportLength];
            bool loggedFirstReport = false;
            bool loggedDecoded = false;
            byte[]? lastNonButtonReport = null;
            while (!cancellationToken.IsCancellationRequested)
            {
                int bytesRead = await stream.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested) break;
                if (bytesRead == 0)
                {
                    AppLogger.Warn($"HID input ended: model={modelType}, path={path}", "HidDeviceReader");
                    break;
                }
                var report = buffer.AsSpan(0, bytesRead);
                string reportHex = FormatDiagnosticReport(report, modelType, keyboardCollection);
                if (!loggedFirstReport)
                {
                    loggedFirstReport = true;
                    AppLogger.Info($"HID received first input report: model={modelType}, reportId=0x{buffer[0]:X2}, len={bytesRead}{reportHex} path={path}", "HidDeviceReader");
                }

                List<RemoteButton> buttons = [];
                bool parsed = G9N9NProtocol.TryParseReport(report, out buttons);
                if (parsed && !loggedDecoded && buttons.Count > 0)
                {
                    loggedDecoded = true;
                    AppLogger.Info($"HID decoded button report: model={modelType}, reportId=0x{buffer[0]:X2}, len={bytesRead}, buttons={buttons.Count}{reportHex} path={path}", "HidDeviceReader");
                }
                if (buttons.Count == 0 && reportHex.Length != 0 &&
                    (lastNonButtonReport == null || !report.SequenceEqual(lastNonButtonReport)))
                {
                    lastNonButtonReport = report.ToArray();
                    string outcome = parsed ? "no mapped buttons" : "unrecognized";
                    AppLogger.Info($"HID input report: model={modelType}, reportId=0x{buffer[0]:X2}, len={bytesRead}, outcome={outcome}{reportHex} path={path}", "HidDeviceReader");
                }
                if (parsed)
                {
                    DispatchButtons(buttons, path, report, reportHex);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                AppLogger.Warn($"HidDeviceReader read loop exception: model={modelType}, path={path}, error={ex.Message}", "HidDeviceReader");
            }
        }
    }

    internal static string FormatDiagnosticReport(ReadOnlySpan<byte> report, RemoteModelType model, bool? keyboardCollection = false)
    {
        // 键盘集合的报告、空报告、以及没认出型号的报告都不记录原始字节。
        if (keyboardCollection != false || report.IsEmpty || model == RemoteModelType.Unknown)
            return string.Empty;
        return $" report={Convert.ToHexString(report)}";
    }

    private void DispatchButtons(List<RemoteButton> currentButtons, string path, ReadOnlySpan<byte> report, string reportHex)
    {
        var currentSet = new HashSet<RemoteButton>(currentButtons);
        var released = new List<RemoteButton>();
        var pressed = new List<RemoteButton>();

        lock (_lock)
        {
            foreach (var btn in _pressedButtons)
            {
                if (!currentSet.Contains(btn)) released.Add(btn);
            }
            foreach (var btn in released) _pressedButtons.Remove(btn);

            foreach (var btn in currentSet)
            {
                if (_pressedButtons.Add(btn)) pressed.Add(btn);
            }
        }

        if (released.Count == 0 && pressed.Count == 0) return;
        string details = $"reportId=0x{report[0]:X2} len={report.Length}{reportHex} path={path}";
        foreach (var btn in released)
        {
            AppLogger.Info($"HidDeviceReader event: {btn} Up {details}", "HidDeviceReader");
            ButtonEvent?.Invoke(btn, false);
        }
        foreach (var btn in pressed)
        {
            AppLogger.Info($"HidDeviceReader event: {btn} Down {details}", "HidDeviceReader");
            ButtonEvent?.Invoke(btn, true);
        }
    }

    public void Stop()
    {
        var toRelease = new List<RemoteButton>();
        CancellationTokenSource? cts;
        SafeFileHandle? handle;
        lock (_lock)
        {
            cts = _cts;
            _cts = null;
            handle = _handle;
            _handle = null;
            ActivePath = null;
            ActiveDeviceInfo = null;
            if (_pressedButtons.Count > 0)
            {
                toRelease.AddRange(_pressedButtons);
                _pressedButtons.Clear();
            }
        }

        try { cts?.Cancel(); } catch { /* 清理：取消失败不影响收尾 */ }
        try { handle?.Dispose(); } catch { }
        try { cts?.Dispose(); } catch { }

        foreach (var btn in toRelease)
        {
            AppLogger.Info($"HidDeviceReader event: {btn} Up (stopped)", "HidDeviceReader");
            ButtonEvent?.Invoke(btn, false);
        }
    }

    public void Dispose()
    {
        Stop();
    }
}
