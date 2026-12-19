// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Core.Models;

namespace RemoteBuddy.Core.Bluetooth;

public enum BluetoothSessionState
{
    Idle = 0,
    Opening,
    Streaming,
    Draining
}

public readonly record struct EtwAttributeFilter(
    ushort HidHandleStart = 0,
    ushort HidHandleEnd = 0,
    ushort[]? ExcludedAttributes = null)
{
    public bool HasHidRange => HidHandleStart > 0 && HidHandleEnd >= HidHandleStart;
}

/// <summary>
/// 一次识别为什么没出字。
///
/// 旧实现把这四种情况一律记成「语音识别结果为空」，日志里看不出区别 ——
/// 于是「用户压根没说话」「说话太短被当误触」「引擎没听清」全被算进同一个白说率，
/// 想优化也无从下手。分开以后，白说率从哪来才说得清。
/// </summary>
public enum SpeechEmptyReason
{
    /// <summary>有文字，什么都没缺。</summary>
    None = 0,

    /// <summary>音频短于 0.1 秒，按误触丢弃。</summary>
    TooShort,

    /// <summary>能量低到基本是静音。门限保守：宁可判「没听清」也不误报「没声音」。</summary>
    TooQuiet,

    /// <summary>模型跑完了，但一个词都没吐出来。</summary>
    NoTranscript,

    /// <summary>识别引擎没挂上，或正好在热词重载时被换掉。</summary>
    NoEngine
}

/// <summary>
/// 一次语音会话在松手那一刻从识别器里取走的音频快照。
///
/// 取走以后这份音频就与识别器的实时缓冲无关：下一轮会话开始时清空缓冲、
/// 或者继续追加新音频，都不会动到它。解码可以晚一点在后台线程里做。
/// </summary>
public interface ISpeechRecognition : IDisposable
{
    /// <summary>对这份快照做识别，返回文字；没识别出来时为空字符串。</summary>
    string Recognize();
    string Recognize(IReadOnlyList<string> preferredTerms) => Recognize();

    /// <summary>这份快照没出字时的原因；有文字时为 <see cref="SpeechEmptyReason.None"/>。</summary>
    SpeechEmptyReason EmptyReason { get; }

    /// <summary>识别时引擎是否已经处于故障状态。</summary>
    bool IsFaulted { get; }
}

public interface IBluetoothManager : IDisposable
{
    bool IsScanning { get; }
    bool IsConnected { get; }
    bool IsReady { get; }
    bool IsStreaming { get; }
    float CurrentGain { get; set; }
    BluetoothSessionState SessionState { get; }
    string ConnectedDeviceName { get; }
    ulong ConnectedDeviceAddress { get; }
    Guid? ConnectedDeviceContainerId { get; }
    RemoteDeviceInformation? ConnectedDeviceInformation { get; }

    event Action<RemoteDevice>? DeviceDiscovered;
    event Action<ulong, bool, string>? ConnectionStatusChanged;
    event Action<ulong>? ConnectedDeviceInformationChanged;
    event Action<ulong>? BatteryLevelChanged { add { } remove { } }
    event Action<ulong, float>? AudioLevelChanged;
    event Action<ulong>? VoiceButtonPressed;
    event Action<ulong>? VoiceSessionStarted;
    event Action<ulong>? VoiceSessionEnded;
    event Action<ulong, string>? AudioOutputFailed { add { } remove { } }

    void StartScanning();
    void StopScanning();
    Task DiscoverPairedRemotesAsync();
    void StartScan();
    void StopScan();
    Task<bool> ConnectAsync(ulong bluetoothAddress);
    void Disconnect();
    Task<bool> StartVoiceSessionAsync();
    Task<bool> StopVoiceSessionAsync();
    ulong VoiceDeviceAddress => IsStreaming ? ConnectedDeviceAddress : 0;

    // 本地语音识别。未注入识别引擎的实现类返回空，行为与原版一致。
    bool HasSpeechRecognizer => false;
    void ResetSpeechBuffer() { }
    string RecognizeSpeech() => string.Empty;

    /// <summary>
    /// 把当前已累积的音频原子地取成一份会话快照并清空实时缓冲。
    /// 松手时调用，保证下一轮会话的清空/追加不会污染这一轮的音频。
    /// 未注入识别引擎的实现返回 null，调用方退回旧的 <see cref="RecognizeSpeech"/> 路径。
    /// </summary>
    ISpeechRecognition? CaptureSpeechRecognition() => null;

    /// <summary>上一次识别为空的原因，用于把白说率拆成「太短 / 静音 / 没听清 / 无引擎」。</summary>
    SpeechEmptyReason LastSpeechEmptyReason => SpeechEmptyReason.None;

    /// <summary>
    /// 识别引擎是不是已经崩过（原生解码崩溃）。
    ///
    /// 蓝牙层会把解码异常吞掉并返回空字符串 —— 异常不能顺着音频线程炸出去 ——
    /// 所以「空结果」到了上层已经没有区别了。要有这个标志才能分清
    /// 「用户没说清」和「引擎坏了」，否则界面只能一律播报「没听清」。
    /// </summary>
    bool HasSpeechRecognizerFaulted => false;

    /// <summary>把「最长时长」的计时起点挪到此刻：连续语音每上屏一段就重来一次。</summary>
    void ExtendVoiceSession() { }

    // Capture the current output's release callback before asynchronous focus or dispatch.
    Action? CaptureVoiceAudioRelease(ulong address) => null;
    IReadOnlyCollection<ulong> ConnectedDeviceAddresses => IsConnected && ConnectedDeviceAddress != 0 ? [ConnectedDeviceAddress] : [];
    bool IsDeviceReady(ulong address) => IsReady && IsConnected && address != 0 && address == ConnectedDeviceAddress;
    Guid? GetDeviceContainerId(ulong address) => address == ConnectedDeviceAddress ? ConnectedDeviceContainerId : null;
    RemoteDeviceInformation? GetDeviceInformation(ulong address) => ConnectedDeviceInformation?.BluetoothAddress == address ? ConnectedDeviceInformation : null;
    // -1 means the remote has not reported a battery level on the current connection.
    int GetBatteryLevel(ulong address) => -1;
    void SetDeviceVoiceSettings(RemoteDevice device)
    {
        if (device.BluetoothAddress != ConnectedDeviceAddress) return;
        CurrentGain = device.Gain;
    }
    void DisconnectDevice(ulong address)
    {
        if (address == ConnectedDeviceAddress) Disconnect();
    }
    void RemoveDevice(ulong address) => DisconnectDevice(address);
    void SetAutoReconnectTargets(IEnumerable<ulong> addresses) { }
    void NotifySystemResume() { }
    void NotifyHidDeviceArrival(ulong? address = null) { }
    Task<bool> StartVoiceSessionAsync(ulong address) => address == ConnectedDeviceAddress ? StartVoiceSessionAsync() : Task.FromResult(false);
    Task<bool> StopVoiceSessionAsync(ulong address) => address == ConnectedDeviceAddress ? StopVoiceSessionAsync() : Task.FromResult(false);
    Task<bool> ProbeButtonSourceAsync(Guid marker, ulong address) => Task.FromResult(false);
    EtwAttributeFilter GetEtwAttributeFilter(ulong address) => default;
}
