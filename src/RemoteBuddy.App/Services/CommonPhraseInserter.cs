// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Automation;
using RemoteBuddy.Core.Diagnostics;
using RemoteBuddy.Platform.Windows.Input;

namespace RemoteBuddy.App.Services;

public sealed record CommonPhraseTarget(
    nint WindowHandle,
    uint ProcessId,
    nint FocusedControlHandle,
    string? FocusedElementRuntimeId)
{
    internal Task<string?>? PendingEditorId { get; init; }
}

internal readonly record struct ElementFocus(
    uint ProcessId, string? RuntimeId, bool IsUnfocusedPane = false, bool IsFocusedEditor = false);

public readonly record struct VoiceDelivery(
    bool Inserted, VoiceFallbackStatus Fallback = VoiceFallbackStatus.NotNeeded, uint? CopiedSequence = null,
    bool DirectTyped = false);

public interface ICommonPhraseInserter
{
    CommonPhraseTarget? CaptureTarget();
    bool IsTargetActive(CommonPhraseTarget target);
    bool InsertText(string text, CommonPhraseTarget? expectedTarget = null);
    uint ClipboardSequence { get; }
    VoiceDelivery InsertVoiceText(string text, CommonPhraseTarget? target, uint initialSequence);
    void RestorePendingClipboard();
}

internal sealed record ClipboardFormatEntry(uint Format, byte[] Data);

internal sealed record ClipboardSnapshot(IReadOnlyList<ClipboardFormatEntry> Entries);

internal sealed record ClipboardPasteLease(ClipboardSnapshot? OriginalSnapshot, uint Sequence);

internal enum ClipboardRestoreStatus
{
    Restored,
    Replaced,
    Retry
}

internal enum ClipboardWriteFailure
{
    None,
    Unavailable,
    SequenceChanged,
    SnapshotUnpreservable,
    WriteFailed
}

internal interface IClipboardAccess
{
    uint Sequence { get; }
    bool PrepareForWrite() => true;
    bool TryWriteTextWithSnapshot(string text, uint expectedSequence,
        ClipboardPasteLease? previousLease, out ClipboardPasteLease? lease, out ClipboardWriteFailure failure);
    ClipboardRestoreStatus RestoreSnapshotIfUnchanged(ClipboardPasteLease lease, out uint sequence);
}

/// <summary>
/// Inserts phrases using Unicode clipboard paste (Ctrl+V) with lease-checked restoration
/// so multi-line text preserves newlines instead of emitting physical Enter keys.
/// </summary>
public sealed class WindowsCommonPhraseInserter : ICommonPhraseInserter
{
    internal static readonly TimeSpan DefaultRestoreDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan RetryRestoreDelay = TimeSpan.FromMilliseconds(150);
    private const int MaxRestoreRetries = 4;

    // 把别的窗口叫回前台之后要留一点时间让激活真的落地，紧接着取的焦点才是新的。
    internal static int ActivationSettleMilliseconds { get; set; } = 120;

    private readonly IClipboardAccess _clipboard;
    private readonly Func<bool> _sendPasteShortcut;
    private readonly Func<CommonPhraseTarget?> _captureTarget;
    private readonly Func<CommonPhraseTarget, bool> _isTargetActive;
    private readonly Action<TimeSpan, Action> _scheduleRestore;
    private readonly Func<nint, bool> _activateTarget;
    private readonly Func<nint, bool> _isWindowValid;
    private readonly Func<string, bool> _sendUnicodeText;
    private readonly TimeSpan _restoreDelay;
    private readonly object _pasteLock = new();
    private ClipboardPasteLease? _pendingRestore;
    // 自己的临时写入及其还原都会改变系统序号，下一句不能误判为用户另复制了内容。
    private sealed record ClipboardRevision(uint SystemSequence, uint OriginalSequence);
    private volatile ClipboardRevision? _revision;

    private uint OriginalSequence(uint sequence) =>
        _revision is { } revision && revision.SystemSequence == sequence ? revision.OriginalSequence : sequence;

    public uint ClipboardSequence => OriginalSequence(_clipboard.Sequence);

    // 上一次「不是我们自己的」前台窗口。用户点过界面再按语音键时，前台已经是我们自己的窗口，
    // 靠它把文字送回用户原来在用的那个程序。
    private nint _lastExternalWindow;

    public WindowsCommonPhraseInserter()
        : this(
            new Win32ClipboardAccess(),
            () => NativeInputSender.SendShortcutClick("Ctrl+V"),
            CaptureTargetImpl,
            IsTargetActiveImpl,
            ScheduleRestoreDefault,
            DefaultRestoreDelay)
    {
    }

    internal WindowsCommonPhraseInserter(
        IClipboardAccess clipboard,
        Func<bool> sendPasteShortcut,
        Func<CommonPhraseTarget?> captureTarget,
        Func<CommonPhraseTarget, bool> isTargetActive,
        Action<TimeSpan, Action> scheduleRestore,
        TimeSpan? restoreDelay = null,
        Func<nint, bool>? activateTarget = null,
        Func<nint, bool>? isWindowValid = null,
        Func<string, bool>? sendUnicodeText = null)
    {
        _clipboard = clipboard;
        _sendPasteShortcut = sendPasteShortcut;
        _captureTarget = captureTarget;
        _isTargetActive = isTargetActive;
        _scheduleRestore = scheduleRestore;
        _activateTarget = activateTarget ?? ActivateWindow;
        _isWindowValid = isWindowValid ?? IsWindow;
        _sendUnicodeText = sendUnicodeText ?? NativeInputSender.SendUnicodeText;
        _restoreDelay = restoreDelay ?? DefaultRestoreDelay;
    }

    public static string NormalizeClipboardText(string text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        return text.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n");
    }

    public CommonPhraseTarget? CaptureTarget()
    {
        var target = _captureTarget();
        if (target is not null)
        {
            _lastExternalWindow = target.WindowHandle;
            return target;
        }

        // 前台是我们自己的窗口（用户刚点过界面）时，上面那次捕获会故意返回空。
        // 用户其实还停在刚才那个程序里：把它叫回前台再锁一次，这一句才不会白说。
        if (_lastExternalWindow == 0 || !_isWindowValid(_lastExternalWindow)) return null;
        if (!_activateTarget(_lastExternalWindow)) return null;
        if (ActivationSettleMilliseconds > 0) Thread.Sleep(ActivationSettleMilliseconds);

        var restored = _captureTarget();
        if (restored == null || restored.WindowHandle != _lastExternalWindow) return null;
        AppLogger.Info($"语音会话开始时前台是本程序窗口，已把上一个窗口叫回前台（进程 {restored.ProcessId}）", "CommonPhraseInserter");
        return restored;
    }

    public bool IsTargetActive(CommonPhraseTarget target) => _isTargetActive(target);

    /// <summary>
    /// 焦点暂时未稳定时再核对一次。只有本程序占着前台时才尝试切回目标窗口。
    /// </summary>
    private bool EnsureTargetForeground(CommonPhraseTarget target)
    {
        if (IsTargetActive(target)) return true;
        if (!_activateTarget(target.WindowHandle)) return false;
        if (ActivationSettleMilliseconds > 0) Thread.Sleep(ActivationSettleMilliseconds);
        return IsTargetActive(target);
    }

    public bool InsertText(string text, CommonPhraseTarget? expectedTarget = null) =>
        Deliver(text, expectedTarget, null).Inserted;

    public VoiceDelivery InsertVoiceText(string text, CommonPhraseTarget? target, uint initialSequence) =>
        Deliver(text, target, initialSequence);

    private VoiceDelivery Deliver(string text, CommonPhraseTarget? expectedTarget, uint? voiceSequence)
    {
        if (string.IsNullOrEmpty(text)) return default;
        // 常用语允许直接发往前台。听写未锁到目标时只允许尝试复制。
        bool canPaste = expectedTarget == null ? voiceSequence == null : EnsureTargetForeground(expectedTarget);
        if (!canPaste && expectedTarget != null)
        {
            string reason = expectedTarget.PendingEditorId is { } pending &&
                (!pending.IsCompletedSuccessfully || pending.Result == null)
                ? "起始面板未能确认输入框" : "窗口或输入焦点已变化";
            AppLogger.Info($"取消粘贴：{reason}", "CommonPhraseInserter");
            if (voiceSequence == null) return default;
        }

        string normalized = NormalizeClipboardText(text);
        // 首次取得窗口句柄需要调度到界面线程，而界面上的还原回调也会拿粘贴锁。
        if (!_clipboard.PrepareForWrite()) return new(false, VoiceFallbackStatus.Failed);
        lock (_pasteLock)
        {
            uint before = _clipboard.Sequence;
            uint original = OriginalSequence(before);
            bool allowFallback = voiceSequence == original;
            if (!canPaste && !allowFallback)
                return new(false, VoiceFallbackStatus.SkippedChanged);

            bool written = _clipboard.TryWriteTextWithSnapshot(normalized, before, _pendingRestore, out var lease, out var writeFailure);
            if (lease != null)
            {
                _pendingRestore = lease;
                _revision = new(lease.Sequence, original);
            }
            if (!written || lease == null)
            {
                if (lease != null) RestoreClipboard(lease, MaxRestoreRetries);
                // 现有剪贴板内容无法安全快照（例如超大图片或特殊句柄格式）时，
                // 不再直接失败：保持剪贴板原样，改用 SendInput 直接把文字打进目标窗口。
                if (writeFailure == ClipboardWriteFailure.SnapshotUnpreservable &&
                    voiceSequence != null && canPaste && expectedTarget != null &&
                    EnsureTargetForeground(expectedTarget) &&
                    _sendUnicodeText(normalized))
                {
                    AppLogger.Info("剪贴板内容无法完整快照，已改为直接输入文字，剪贴板保持原样", "CommonPhraseInserter");
                    return new(true, DirectTyped: true);
                }
                AppLogger.Warn("Common phrase insertion aborted: failed to write text to clipboard", "CommonPhraseInserter");
                return new(false, _clipboard.Sequence == before
                    ? VoiceFallbackStatus.Failed : VoiceFallbackStatus.SkippedChanged);
            }

            bool pasted = false;
            try
            {
                pasted = canPaste && (expectedTarget == null || EnsureTargetForeground(expectedTarget)) &&
                    _clipboard.Sequence == lease.Sequence && _sendPasteShortcut();
            }
            catch (Exception ex)
            {
                AppLogger.Warn($"粘贴时出错：{ex.GetType().Name}", "CommonPhraseInserter");
            }

            if (pasted)
            {
                ScheduleRestore(lease, _restoreDelay, MaxRestoreRetries);
                return new(true);
            }

            // 目标已变化或快捷键发送失败。沿用已经写好的文本，取消还原，绝不再发一次按键。
            if (allowFallback && _clipboard.Sequence == lease.Sequence)
            {
                _pendingRestore = null;
                _revision = null;
                return new(false, VoiceFallbackStatus.Copied, lease.Sequence);
            }
            RestoreClipboard(lease, MaxRestoreRetries);
            return new(false, VoiceFallbackStatus.SkippedChanged);
        }
    }

    public void RestorePendingClipboard()
    {
        lock (_pasteLock)
        {
            if (_pendingRestore is { } lease) RestoreClipboard(lease, 0);
        }
    }

    private void ScheduleRestore(ClipboardPasteLease lease, TimeSpan delay, int retries)
    {
        _scheduleRestore(delay, () =>
        {
            lock (_pasteLock)
            {
                RestoreClipboard(lease, retries);
            }
        });
    }

    private void RestoreClipboard(ClipboardPasteLease lease, int retries)
    {
        if (!ReferenceEquals(_pendingRestore, lease)) return;

        var status = _clipboard.RestoreSnapshotIfUnchanged(lease, out uint sequence);
        // 部分格式还原后重试时，新的序号同样属于这次临时粘贴。
        if (status != ClipboardRestoreStatus.Replaced)
            _revision = new(sequence, OriginalSequence(lease.Sequence));
        if (status != ClipboardRestoreStatus.Retry)
        {
            _pendingRestore = null;
            return;
        }

        // A partial write has its own sequence. Keep the original snapshot
        // while the clipboard still belongs to this paste, including between pastes.
        var retryLease = lease with { Sequence = sequence };
        _pendingRestore = retryLease;
        if (retries > 0) ScheduleRestore(retryLease, RetryRestoreDelay, retries - 1);
        else AppLogger.Warn("Could not restore the clipboard after inserting a common phrase.", "CommonPhraseInserter");
    }

    private static void ScheduleRestoreDefault(TimeSpan delay, Action callback)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        _ = Task.Delay(delay).ContinueWith(_ =>
        {
            if (dispatcher is { HasShutdownStarted: false })
                dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, callback);
        }, TaskScheduler.Default);
    }

    private static CommonPhraseTarget? CaptureTargetImpl()
    {
        nint hwnd = GetForegroundWindow();
        if (hwnd == 0) return null;

        uint threadId = GetWindowThreadProcessId(hwnd, out uint pid);
        if (threadId == 0 || pid == 0 || pid == (uint)Environment.ProcessId)
        {
            return null;
        }

        nint focusHwnd = 0;
        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(threadId, ref info))
        {
            focusHwnd = info.hwndFocus;
        }

        return CaptureFocus(new CommonPhraseTarget(hwnd, pid, focusHwnd, null),
            () => ReadElementFocus(focusHwnd, inspectControl: true), IsNativeTargetActive);
    }

    internal static CommonPhraseTarget? CaptureFocus(CommonPhraseTarget target,
        Func<ElementFocus> readFocus, Func<CommonPhraseTarget, bool> isNativeActive)
    {
        var first = readFocus();
        if (!isNativeActive(target) || (first.ProcessId != 0 && first.ProcessId != target.ProcessId))
            return null;
        if (first.RuntimeId == null) return target.FocusedControlHandle != 0 ? target : null;
        target = target with { FocusedElementRuntimeId = first.RuntimeId };
        if (!first.IsUnfocusedPane || target.FocusedControlHandle == 0) return target;

        // UIA 首次唤醒渲染器时可能只返回没有键盘焦点的外层面板。
        // 在按下时立即补读，不阻塞录音界面，也不等到松手才重新选输入框。
        long start = Stopwatch.GetTimestamp();
        return target with { PendingEditorId = Task.Run(ResolveEditorAsync) };

        async Task<string?> ResolveEditorAsync()
        {
            var budget = TimeSpan.FromMilliseconds(150);
            for (int attempt = 0; attempt < 6; attempt++)
            {
                if (attempt > 0) await Task.Delay(20).ConfigureAwait(false);
                if (Stopwatch.GetElapsedTime(start) >= budget || !isNativeActive(target)) return null;
                var next = readFocus();
                if (Stopwatch.GetElapsedTime(start) >= budget || !isNativeActive(target)) return null;
                if (next.ProcessId != 0 && next.ProcessId != target.ProcessId) return null;
                // 面板被替换时 UIA 树可能短暂无节点。只在原生焦点没变的时间窗内继续等。
                if (next.RuntimeId == null) continue;
                if (next.IsFocusedEditor) return next.RuntimeId;
                if (!next.IsUnfocusedPane || next.RuntimeId != first.RuntimeId) return null;
            }
            return null;
        }
    }

    private static bool ActivateWindow(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd)) return false;
        nint foreground = GetForegroundWindow();
        if (foreground == hwnd) return true;
        // 只从本程序收回焦点，不能抢回用户已主动切走的窗口。
        if (GetWindowThreadProcessId(foreground, out uint pid) == 0 || pid != Environment.ProcessId)
            return false;
        return SetForegroundWindow(hwnd);
    }

    private static bool IsTargetActiveImpl(CommonPhraseTarget target)
    {
        if (!IsNativeTargetActive(target)) return false;
        if (target.FocusedElementRuntimeId == null) return true;
        return MatchesFocus(target, ReadElementFocus(target.FocusedControlHandle,
            inspectControl: target.PendingEditorId != null || target.FocusedElementRuntimeId.StartsWith("caret:", StringComparison.Ordinal))) &&
            IsNativeTargetActive(target);
    }

    internal static bool MatchesFocus(CommonPhraseTarget target, ElementFocus current)
    {
        if (current.ProcessId != target.ProcessId || current.RuntimeId == null) return false;
        if (target.PendingEditorId is { } pending)
            return pending.IsCompletedSuccessfully && pending.Result == current.RuntimeId;
        return current.RuntimeId == target.FocusedElementRuntimeId;
    }

    private static bool IsNativeTargetActive(CommonPhraseTarget target)
    {
        nint currentHwnd = GetForegroundWindow();
        if (currentHwnd == 0 || currentHwnd != target.WindowHandle) return false;

        uint threadId = GetWindowThreadProcessId(currentHwnd, out uint currentPid);
        if (threadId == 0 || currentPid != target.ProcessId || currentPid == (uint)Environment.ProcessId)
        {
            return false;
        }

        if (target.FocusedControlHandle != 0)
        {
            var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
            if (!GetGUIThreadInfo(threadId, ref info) || info.hwndFocus != target.FocusedControlHandle)
            {
                return false;
            }
        }

        return true;
    }

    internal static ElementFocus CaretEditor(ElementFocus pane, uint editorPid, string? editorId,
        bool writable, bool password, bool containsCaret)
    {
        if (!pane.IsUnfocusedPane || pane.ProcessId == 0 || pane.ProcessId != editorPid ||
            pane.RuntimeId == null || string.IsNullOrEmpty(editorId) || !writable || password || !containsCaret)
            return pane;
        return new ElementFocus(editorPid, $"caret:{pane.RuntimeId}:{editorId}", IsFocusedEditor: true);
    }

    // Some rendered controls report the host pane as focused, while the OS caret
    // is inside a child Edit. Never infer the destination from the mouse or the
    // presence of a single editor. Recheck the same relationship before paste.
    private static ElementFocus ReadCaretEditor(ElementFocus pane, nint focusHwnd)
    {
        if (focusHwnd == 0) return pane;
        uint thread = GetWindowThreadProcessId(focusHwnd, out uint owner);
        var info = new GUITHREADINFO { cbSize = (uint)Marshal.SizeOf<GUITHREADINFO>() };
        if (thread == 0 || owner != pane.ProcessId || !GetGUIThreadInfo(thread, ref info) ||
            info.hwndFocus != focusHwnd || info.hwndCaret != focusHwnd ||
            info.rcCaret.Bottom <= info.rcCaret.Top) return pane;
        var origin = new POINT { X = info.rcCaret.Left, Y = info.rcCaret.Top };
        if (!ClientToScreen(focusHwnd, ref origin)) return pane;
        var point = new System.Windows.Point(origin.X, origin.Y);
        var request = new CacheRequest();
        request.Add(AutomationElement.ControlTypeProperty);
        request.Add(AutomationElement.IsEnabledProperty);
        request.Add(AutomationElement.IsOffscreenProperty);
        request.Add(AutomationElement.ProcessIdProperty);
        request.Add(AutomationElement.IsPasswordProperty);
        request.Add(AutomationElement.BoundingRectangleProperty);
        request.Add(ValuePattern.IsReadOnlyProperty);
        using var scope = request.Activate();
        var editor = AutomationElement.FromPoint(point);
        if (editor == null) return pane;
        var item = editor.Cached;
        if (item.ControlType != ControlType.Edit || !item.IsEnabled || item.IsOffscreen) return pane;
        int[]? id = editor.GetRuntimeId();
        return CaretEditor(pane, (uint)item.ProcessId, id is { Length: > 0 } ? string.Join('.', id) : null,
            editor.GetCachedPropertyValue(ValuePattern.IsReadOnlyProperty, true) is false,
            item.IsPassword, item.BoundingRectangle.Contains(point));
    }

    private static ElementFocus ReadElementFocus(nint focusHwnd, bool inspectControl)
    {
        ElementFocus result = default;
        try
        {
            var focused = AutomationElement.FocusedElement;
            if (focused == null) return default;
            uint pid = (uint)focused.Current.ProcessId;
            int[]? runtimeId = focused.GetRuntimeId();
            result = new ElementFocus(pid, runtimeId is { Length: > 0 } ? string.Join('.', runtimeId) : null);
            if (!inspectControl) return result;

            var item = focused.Current;
            var type = item.ControlType;
            if (type == ControlType.Pane)
            {
                result = result with { IsUnfocusedPane = !item.HasKeyboardFocus };
                if (result.IsUnfocusedPane && item.NativeWindowHandle == focusHwnd)
                    return ReadCaretEditor(result, focusHwnd);
                return result;
            }
            if (type == ControlType.Edit || type == ControlType.Document || type == ControlType.ComboBox)
                return result with { IsFocusedEditor = item.HasKeyboardFocus && !item.IsPassword };
            return result;
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or COMException or
            InvalidOperationException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // 读取可选控件属性失败时仍然保留已取得的标识，不能退化为只比较窗口。
            return result;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [DllImport("user32.dll")]
    private static extern bool ClientToScreen(nint hwnd, ref POINT point);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GUITHREADINFO
    {
        public uint cbSize;
        public uint flags;
        public nint hwndActive;
        public nint hwndFocus;
        public nint hwndCapture;
        public nint hwndMenuOwner;
        public nint hwndMoveSize;
        public nint hwndCaret;
        public RECT rcCaret;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GUITHREADINFO pgui);
}

internal sealed class Win32ClipboardAccess : IClipboardAccess
{
    private const uint CF_TEXT = 1;
    private const uint CF_BITMAP = 2;
    private const uint CF_METAFILEPICT = 3;
    private const uint CF_PALETTE = 9;
    private const uint CF_UNICODETEXT = 13;
    private const uint CF_ENHMETAFILE = 14;
    private const uint CF_DIB = 8;
    private const uint CF_DIBV5 = 17;
    private const uint CF_OWNERDISPLAY = 0x0080;
    private const uint CF_DSPTEXT = 0x0081;
    private const uint CF_DSPBITMAP = 0x0082;
    private const uint CF_DSPMETAFILEPICT = 0x0083;
    private const uint CF_DSPENHMETAFILE = 0x008E;
    private const uint CF_PRIVATEFIRST = 0x0200;
    private const uint CF_GDIOBJLAST = 0x03FF;
    private const uint GMEM_MOVEABLE = 0x0002;
    // 手机截图/照片的 DIB + PNG 很容易超过原来的 32MB：一旦超限就会整句注入失败。
    // 快照只保留到粘贴后的短暂还原窗口，128MB 足够覆盖常见大图。
    private const long MaxSnapshotBytes = 128L * 1024 * 1024;

    private static readonly uint ExcludeMonitorFormat = RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing");
    private static readonly uint ClipboardHistoryFormat = RegisterClipboardFormatW("CanIncludeInClipboardHistory");
    private static readonly uint CloudClipboardFormat = RegisterClipboardFormatW("CanUploadToCloudClipboard");
    private static readonly uint DataObjectFormat = RegisterClipboardFormatW("DataObject");
    private static readonly uint OlePrivateDataFormat = RegisterClipboardFormatW("Ole Private Data");

    private readonly Func<nint> _resolveOwnerHwnd;
    private nint _cachedOwnerHwnd;

    public Win32ClipboardAccess()
        : this(ResolveApplicationOwnerHwnd)
    {
    }

    internal Win32ClipboardAccess(Func<nint> resolveOwnerHwnd)
    {
        _resolveOwnerHwnd = resolveOwnerHwnd;
    }

    public uint Sequence => GetClipboardSequenceNumber();

    public bool PrepareForWrite() => GetValidOwnerHwnd() != 0;

    public bool TryWriteTextWithSnapshot(string text, uint expectedSequence,
        ClipboardPasteLease? previousLease, out ClipboardPasteLease? lease, out ClipboardWriteFailure failure)
    {
        lease = null;
        failure = ClipboardWriteFailure.None;

        nint ownerHwnd = Volatile.Read(ref _cachedOwnerHwnd);
        if (ownerHwnd == 0 || !IsWindow(ownerHwnd))
        {
            AppLogger.Warn("Clipboard write aborted: no valid application owner window handle", "CommonPhraseInserter");
            failure = ClipboardWriteFailure.Unavailable;
            return false;
        }

        if (!TryOpenClipboardWithRetry(ownerHwnd))
        {
            AppLogger.Warn($"剪贴板写入中止：{ClipboardOpenRetries * ClipboardOpenRetryDelayMs}ms 内没能打开剪贴板，多半被别的程序占着", "CommonPhraseInserter");
            failure = ClipboardWriteFailure.Unavailable;
            return false;
        }
        try
        {
            // 等待其他进程释放剪贴板期间可能已被用户改写，必须在打开之后再比较。
            if (GetClipboardSequenceNumber() != expectedSequence)
            {
                failure = ClipboardWriteFailure.SequenceChanged;
                return false;
            }
            ClipboardSnapshot? snapshot;
            if (previousLease != null && previousLease.Sequence == GetClipboardSequenceNumber())
            {
                snapshot = previousLease.OriginalSnapshot;
            }
            else if (!TryCaptureSnapshotLocked(out snapshot))
            {
                // 完全没有可保存的格式：不清空剪贴板；上层会改用直接输入兜底。
                AppLogger.Warn("剪贴板写入中止：现有内容无法保留，放弃清空", "CommonPhraseInserter");
                failure = ClipboardWriteFailure.SnapshotUnpreservable;
                return false;
            }

            if (GetClipboardSequenceNumber() != expectedSequence)
            {
                failure = ClipboardWriteFailure.SequenceChanged;
                return false;
            }
            if (!EmptyClipboard())
            {
                AppLogger.Warn("剪贴板写入中止：清空剪贴板失败", "CommonPhraseInserter");
                failure = ClipboardWriteFailure.WriteFailed;
                return false;
            }
            if (!TrySetUnicodeText(text))
            {
                AppLogger.Warn("剪贴板写入中止：写入文本失败", "CommonPhraseInserter");
                if (snapshot is { Entries.Count: > 0 } && !TryRestoreEntriesLocked(snapshot))
                {
                    lease = new ClipboardPasteLease(snapshot, GetClipboardSequenceNumber());
                }
                failure = ClipboardWriteFailure.WriteFailed;
                return false;
            }

            if (!SetExclusionMetadata())
                AppLogger.Warn("未能写入全部剪贴板历史及同步排除标记", "CommonPhraseInserter");
            lease = new ClipboardPasteLease(snapshot, GetClipboardSequenceNumber());
            return true;
        }
        finally
        {
            CloseClipboard();
            if (lease != null)
                lease = lease with { Sequence = SequenceAfterClose(ownerHwnd, lease.Sequence) };
        }
    }

    // Windows 在关闭剪贴板时可能补齐派生格式并再次递增序号。只认自己窗口仍持有的那次写入；
    // 若其他程序已抢先复制，保留旧序号，让后续校验拒绝粘贴和还原。
    private static uint SequenceAfterClose(nint owner, uint beforeClose)
    {
        uint afterClose = GetClipboardSequenceNumber();
        return GetClipboardOwner() == owner ? afterClose : beforeClose;
    }

    public ClipboardRestoreStatus RestoreSnapshotIfUnchanged(ClipboardPasteLease lease, out uint sequence)
    {
        sequence = lease.Sequence;
        if (GetClipboardSequenceNumber() != sequence) return ClipboardRestoreStatus.Replaced;

        // The paste already established an owner. A background restore must
        // never wait for the dispatcher while holding the paste lock.
        nint ownerHwnd = Volatile.Read(ref _cachedOwnerHwnd);
        if (ownerHwnd == 0 || !IsWindow(ownerHwnd) || !TryOpenClipboardWithRetry(ownerHwnd))
            return ClipboardRestoreStatus.Retry;
        bool cleared = false;
        try
        {
            if (GetClipboardSequenceNumber() != sequence) return ClipboardRestoreStatus.Replaced;
            if (!EmptyClipboard()) return ClipboardRestoreStatus.Retry;
            cleared = true;

            if (lease.OriginalSnapshot is { Entries.Count: > 0 } snapshot && !TryRestoreEntriesLocked(snapshot))
            {
                sequence = GetClipboardSequenceNumber();
                return ClipboardRestoreStatus.Retry;
            }
            sequence = GetClipboardSequenceNumber();
            return ClipboardRestoreStatus.Restored;
        }
        finally
        {
            CloseClipboard();
            if (cleared) sequence = SequenceAfterClose(ownerHwnd, sequence);
        }
    }

    private nint GetValidOwnerHwnd()
    {
        nint cached = Volatile.Read(ref _cachedOwnerHwnd);
        if (cached != 0 && IsWindow(cached)) return cached;

        nint resolved = _resolveOwnerHwnd();
        if (resolved != 0 && IsWindow(resolved))
        {
            Volatile.Write(ref _cachedOwnerHwnd, resolved);
            return resolved;
        }

        Volatile.Write(ref _cachedOwnerHwnd, 0);
        return 0;
    }

    private static nint ResolveApplicationOwnerHwnd()
    {
        var app = System.Windows.Application.Current;
        if (app == null) return 0;

        nint ReadMainWindowHandle()
        {
            if (app.MainWindow is not { } mainWindow) return 0;
            var helper = new System.Windows.Interop.WindowInteropHelper(mainWindow);
            return helper.Handle != 0 ? helper.Handle : helper.EnsureHandle();
        }

        if (app.Dispatcher.CheckAccess())
        {
            return ReadMainWindowHandle();
        }

        try
        {
            return app.Dispatcher.Invoke(ReadMainWindowHandle);
        }
        catch
        {
            return 0;
        }
    }

    // 剪贴板被别的程序占住往往只有几十毫秒（实测 20ms 后就能写进去），
    // 原先 10 次 × 10ms 的窗口偶尔会错过，这一整句识别结果就只能降级成「已复制」。
    // 拉到 12 次 × 15ms，总等待 180ms —— 仍在一次说话间隔之内，不会挡手。
    private const int ClipboardOpenRetries = 12;
    private const int ClipboardOpenRetryDelayMs = 15;

    private static bool TryOpenClipboardWithRetry(nint ownerHwnd)
    {
        if (ownerHwnd == 0) return false;
        for (int attempt = 0; attempt < ClipboardOpenRetries; attempt++)
        {
            if (OpenClipboard(ownerHwnd)) return true;
            Thread.Sleep(ClipboardOpenRetryDelayMs);
        }
        return false;
    }

    internal static bool TryCaptureSnapshotFromFormats(
        IReadOnlyList<uint> formats,
        Func<uint, byte[]?> readFormatBytes,
        out ClipboardSnapshot? snapshot,
        long maxBytes = MaxSnapshotBytes,
        Action<string>? reportSkipped = null)
    {
        snapshot = null;
        if (formats.Count == 0)
        {
            snapshot = new ClipboardSnapshot([]);
            return true;
        }

        bool hasDib = formats.Contains(CF_DIB) || formats.Contains(CF_DIBV5);
        long totalBytes = 0;
        var entries = new List<ClipboardFormatEntry>(formats.Count);

        foreach (uint fmt in formats)
        {
            if (fmt is CF_BITMAP or CF_PALETTE)
            {
                // Windows synthesizes CF_BITMAP/CF_PALETTE from CF_DIB/CF_DIBV5.
                if (hasDib) continue;
                reportSkipped?.Invoke($"{ClipboardFormatLabel(fmt)}: 没有 DIB 可替代");
                continue;
            }

            // CF_DIB 和 CF_DIBV5 是同一张位图的两个头版本，两份都存会让大图快照直接翻倍。
            // 保留兼容面更广的 CF_DIB，省略 DIBV5 副本。
            if (fmt == CF_DIBV5 && formats.Contains(CF_DIB))
            {
                continue;
            }

            if (IsUnsupportedHandleFormat(fmt))
            {
                reportSkipped?.Invoke($"{ClipboardFormatLabel(fmt)}: 不支持保存该格式");
                continue;
            }

            if ((DataObjectFormat != 0 && fmt == DataObjectFormat) ||
                (OlePrivateDataFormat != 0 && fmt == OlePrivateDataFormat))
            {
                continue;
            }

            byte[]? data = readFormatBytes(fmt);
            if (data == null || data.Length == 0)
            {
                reportSkipped?.Invoke($"{ClipboardFormatLabel(fmt)}: 读取失败");
                continue;
            }
            if (totalBytes + data.Length > maxBytes)
            {
                reportSkipped?.Invoke($"{ClipboardFormatLabel(fmt)}: {data.Length} 字节超出快照上限 {maxBytes}");
                continue;
            }

            totalBytes += data.Length;
            entries.Add(new ClipboardFormatEntry(fmt, data));
        }

        if (entries.Count == 0)
        {
            return false;
        }

        snapshot = new ClipboardSnapshot(entries);
        return true;
    }

    private static string ClipboardFormatLabel(uint format) => format switch
    {
        CF_TEXT => "CF_TEXT",
        CF_BITMAP => "CF_BITMAP",
        CF_METAFILEPICT => "CF_METAFILEPICT",
        CF_DIB => "CF_DIB",
        CF_PALETTE => "CF_PALETTE",
        CF_UNICODETEXT => "CF_UNICODETEXT",
        CF_ENHMETAFILE => "CF_ENHMETAFILE",
        CF_DIBV5 => "CF_DIBV5",
        CF_OWNERDISPLAY => "CF_OWNERDISPLAY",
        _ => $"0x{format:X}"
    };

    private static bool TryCaptureSnapshotLocked(out ClipboardSnapshot? snapshot)
    {
        snapshot = null;
        var formats = new List<uint>();
        uint fmt = 0;
        while (true)
        {
            fmt = EnumClipboardFormats(fmt);
            if (fmt == 0)
            {
                if (Marshal.GetLastWin32Error() != 0) return false;
                break;
            }
            formats.Add(fmt);
        }

        var skipped = new List<string>();
        if (!TryCaptureSnapshotFromFormats(formats, ReadClipboardFormatBytesLocked, out snapshot, MaxSnapshotBytes, skipped.Add))
        {
            return false;
        }
        if (skipped.Count > 0)
        {
            AppLogger.Warn(
                $"剪贴板快照已降级：以下格式无法完整保留，粘贴后不会还原：{string.Join("; ", skipped)}",
                "CommonPhraseInserter");
        }
        return true;
    }

    private static bool IsUnsupportedHandleFormat(uint format) =>
        format is CF_METAFILEPICT or CF_ENHMETAFILE or CF_OWNERDISPLAY
            or CF_DSPTEXT or CF_DSPBITMAP or CF_DSPMETAFILEPICT or CF_DSPENHMETAFILE ||
        format is >= CF_PRIVATEFIRST and <= CF_GDIOBJLAST;

    private static byte[]? ReadClipboardFormatBytesLocked(uint format)
    {
        IntPtr handle = GetClipboardData(format);
        if (handle == IntPtr.Zero) return null;

        nuint size = GlobalSize(handle);
        if (size == 0 || size > (nuint)MaxSnapshotBytes) return null;

        IntPtr ptr = GlobalLock(handle);
        if (ptr == IntPtr.Zero) return null;
        try
        {
            byte[] data = new byte[(int)size];
            Marshal.Copy(ptr, data, 0, data.Length);
            return data;
        }
        finally
        {
            GlobalUnlock(handle);
        }
    }

    private static bool TryRestoreEntriesLocked(ClipboardSnapshot snapshot)
    {
        bool allRestored = true;
        foreach (var entry in snapshot.Entries)
        {
            if (!TrySetClipboardBytes(entry.Format, entry.Data))
            {
                allRestored = false;
            }
        }
        return allRestored;
    }

    private static bool TrySetUnicodeText(string text)
    {
        byte[] bytes = new byte[checked((text.Length + 1) * sizeof(char))];
        System.Text.Encoding.Unicode.GetBytes(text, 0, text.Length, bytes, 0);
        return TrySetClipboardBytes(CF_UNICODETEXT, bytes);
    }

    private static bool TrySetClipboardBytes(uint format, byte[] bytes)
    {
        if (bytes.Length == 0) return false;
        IntPtr hGlobal = GlobalAlloc(GMEM_MOVEABLE, (UIntPtr)bytes.Length);
        if (hGlobal == IntPtr.Zero) return false;

        IntPtr ptr = GlobalLock(hGlobal);
        if (ptr == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        try
        {
            Marshal.Copy(bytes, 0, ptr, bytes.Length);
        }
        finally
        {
            GlobalUnlock(hGlobal);
        }

        if (SetClipboardData(format, hGlobal) == IntPtr.Zero)
        {
            GlobalFree(hGlobal);
            return false;
        }

        return true;
    }

    private static bool SetExclusionMetadata()
    {
        static bool SetFlag(uint format, int value) =>
            format != 0 && TrySetClipboardBytes(format, BitConverter.GetBytes(value)) &&
            IsClipboardFormatAvailable(format);

        // 三项独立尝试，任一失败不能短路掉后续保护。
        return SetFlag(ExcludeMonitorFormat, 1) &
               SetFlag(ClipboardHistoryFormat, 0) &
               SetFlag(CloudClipboardFormat, 0);
    }

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(IntPtr hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetClipboardData(uint uFormat, IntPtr hMem);

    [DllImport("user32.dll")]
    private static extern uint GetClipboardSequenceNumber();

    [DllImport("user32.dll")]
    private static extern nint GetClipboardOwner();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalAlloc(uint uFlags, UIntPtr dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalLock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(IntPtr hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GlobalFree(IntPtr hMem);

    [DllImport("kernel32.dll")]
    private static extern nuint GlobalSize(IntPtr hMem);
}
