// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Diagnostics;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class VoiceDeliveryTests
{
    private readonly ClipboardStub _clipboard = new();
    private readonly Queue<Action> _restores = new();
    private readonly WindowsCommonPhraseInserter _inserter;
    private readonly LocalVoiceInputService _service;
    private CommonPhraseTarget? _target = new(1, 2, 3, "editor");
    private bool _focused = true;
    private Func<bool> _paste = () => true;
    private int _pastes;
    private int _enters;
    private string _typedText = string.Empty;
    private int _typedCount;
    private bool _typedOk = true;

    public VoiceDeliveryTests()
    {
        AppLogger.DefaultLogDirectoryOverride = Path.Combine(AppContext.BaseDirectory, "test-logs");
        _inserter = new WindowsCommonPhraseInserter(_clipboard,
            () => { _pastes++; return _paste(); },
            () => _target, _ => _focused, (_, restore) => _restores.Enqueue(restore),
            activateTarget: _ => false, isWindowValid: _ => false,
            sendUnicodeText: text =>
            {
                _typedCount++;
                _typedText = text;
                return _typedOk;
            });
        _service = new LocalVoiceInputService(_inserter, () => "测试文本", () => { },
            () => { _enters++; return true; }, sendEnterAfterInsert: false, enterSettleDelay: TimeSpan.Zero);
    }

    [Fact]
    public void QuickReleaseWithoutTargetCopiesOnceEvenWithNoHud()
    {
        _target = null;
        _service.UpdatePreferences(true);
        var session = _service.BeginSessionWithReleasedAudio();
        var result = _service.EndSession(session);
        Assert.Equal(result, _service.EndSession(session));
        var hud = result.ForHud(17, true, _inserter.ClipboardSequence);
        Assert.Equal(new VoiceHudResult(17, VoiceInputOutcome.InsertFailed,
            Fallback: VoiceFallbackStatus.Copied, QuickRelease: true), hud);
        Assert.DoesNotContain(result.Text, hud.ToString());
        Assert.Equal(result.Text, _clipboard.Text);
        Assert.Equal(1, _clipboard.Writes);
        Assert.Empty(_restores);
        Assert.Equal(0, _pastes);
        Assert.Equal(0, _enters);
    }

    [Fact]
    public void MissingClipboardOwnerDoesNotClearOrPaste()
    {
        _clipboard.HasOwner = false;
        var result = _service.EndSession(_service.BeginSession());
        Assert.Equal(VoiceFallbackStatus.Failed, result.Fallback);
        Assert.Equal("原内容", _clipboard.Text);
        Assert.Equal(0, _clipboard.Writes);
        Assert.Equal(0, _pastes);
    }

    [Fact]
    public void ClipboardBusyDoesNotClaimSuccessOrRetryPaste()
    {
        _clipboard.Busy = true;
        var result = _service.EndSession(_service.BeginSession());
        Assert.Equal(VoiceFallbackStatus.Failed, result.Fallback);
        Assert.Equal("原内容", _clipboard.Text);
        Assert.Equal(0, _pastes);
        Assert.Equal(0, _clipboard.Writes);
    }

    [Fact]
    public void UserCopyDuringRecognitionWinsOverOldFallback()
    {
        var old = _service.BeginSession();
        _service.MarkKeyReleased(old);
        _service.BeginSession();
        _clipboard.UserCopy("用户新内容");
        _focused = false;
        var result = _service.EndSession(old);
        Assert.Equal(VoiceFallbackStatus.SkippedChanged, result.Fallback);
        Assert.Equal("用户新内容", _clipboard.Text);
        Assert.Equal(0, _clipboard.Writes);
        Assert.Equal(0, _pastes);
    }

    [Fact]
    public void ClipboardChangedWhileOpeningIsNotCleared()
    {
        _clipboard.BeforeOpen = () => _clipboard.UserCopy("刚复制");
        var result = _service.EndSession(_service.BeginSession());
        Assert.Equal(VoiceFallbackStatus.SkippedChanged, result.Fallback);
        Assert.Equal("刚复制", _clipboard.Text);
        Assert.Equal(0, _pastes);
    }

    [Fact]
    public void NeverPastesAnotherApplicationsClipboard()
    {
        _clipboard.AfterWrite = () => _clipboard.UserCopy("外部内容");
        var result = _service.EndSession(_service.BeginSession());
        Assert.Equal(VoiceFallbackStatus.SkippedChanged, result.Fallback);
        Assert.Equal(0, _pastes);
        Assert.Equal("外部内容", _clipboard.Text);
    }

    [Fact]
    public void FailedShortcutKeepsSingleWriteAndRechecksBeforeNotification()
    {
        _paste = () => false;
        var result = _service.EndSession(_service.BeginSession());
        Assert.Equal(1, _pastes);
        Assert.Equal(1, _clipboard.Writes);
        Assert.Equal(VoiceFallbackStatus.Copied, result.Fallback);
        _clipboard.UserCopy("已替换");
        var hud = result.ForHud(1, false, _inserter.ClipboardSequence);
        Assert.Equal(VoiceFallbackStatus.SkippedChanged, hud.Fallback);
        Assert.Equal("已替换", _clipboard.Text);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EarlierPasteRestoreDoesNotEraseOrSuppressNextFallback(bool restoreFirst)
    {
        var first = _service.EndSession(_service.BeginSession());
        Assert.True(first.IsInserted);
        var second = _service.BeginSession();
        _focused = false;
        if (restoreFirst) _restores.Dequeue()();
        var result = _service.EndSession(second);
        if (!restoreFirst) _restores.Dequeue()();
        _inserter.RestorePendingClipboard();
        Assert.Equal(VoiceFallbackStatus.Copied, result.Fallback);
        Assert.Equal(result.Text, _clipboard.Text);
        Assert.Equal(2, _clipboard.Writes);
        Assert.Equal(1, _pastes);
    }

    [Fact]
    public void PartialRestoreRetryDoesNotLookLikeAUserCopy()
    {
        Assert.True(_service.EndSession(_service.BeginSession()).IsInserted);
        var second = _service.BeginSession();
        _clipboard.PartialRestoreOnce = true;
        _restores.Dequeue()();
        _restores.Dequeue()();
        Assert.Equal("原内容", _clipboard.Text);

        _focused = false;
        var result = _service.EndSession(second);
        Assert.Equal(VoiceFallbackStatus.Copied, result.Fallback);
        Assert.Equal(result.Text, _clipboard.Text);
    }

    [Fact]
    public void UserCopyBeforeFailedDispatchIsRestored()
    {
        var session = _service.BeginSession();
        _clipboard.UserCopy("新内容");
        _paste = () => false;
        var result = _service.EndSession(session);
        Assert.Equal(VoiceFallbackStatus.SkippedChanged, result.Fallback);
        Assert.Equal("新内容", _clipboard.Text);
    }

    [Fact]
    public void SnapshotUnpreservableFallsBackToDirectTypingWithoutTouchingClipboard()
    {
        _clipboard.SnapshotUnpreservable = true;
        var delivery = _inserter.InsertVoiceText("测试文本", _target, _inserter.ClipboardSequence);
        Assert.True(delivery.Inserted);
        Assert.True(delivery.DirectTyped);
        Assert.Equal("测试文本", _typedText);
        Assert.Equal(1, _typedCount);
        Assert.Equal(0, _clipboard.Writes);
        Assert.Equal("原内容", _clipboard.Text);
        Assert.Equal(0, _pastes);
    }

    [Fact]
    public void SnapshotUnpreservableWithTypingFailureReportsFailed()
    {
        _clipboard.SnapshotUnpreservable = true;
        _typedOk = false;
        var result = _service.EndSession(_service.BeginSession());
        Assert.Equal(VoiceFallbackStatus.Failed, result.Fallback);
        Assert.Equal(1, _typedCount);
        Assert.Equal(0, _clipboard.Writes);
        Assert.Equal("原内容", _clipboard.Text);
        Assert.Equal(0, _pastes);
    }

    [Fact]
    public void OnlyDictationRetainsFailedPaste()
    {
        _paste = () => false;
        Assert.False(_inserter.InsertText("常用语", _target));
        Assert.Equal("原内容", _clipboard.Text);
    }

    [Fact]
    public void TargetLostAfterPasteDoesNotSendEnterOrPasteAgain()
    {
        _service.UpdatePreferences(true);
        _paste = () => { _focused = false; return true; };
        var result = _service.EndSession(_service.BeginSession());
        var hud = result.ForHud(2, false, _inserter.ClipboardSequence);
        Assert.Equal(VoiceInputOutcome.Inserted, hud.Outcome);
        Assert.True(hud.EnterExpected);
        Assert.False(hud.EnterSent);
        Assert.Equal(0, _enters);
        Assert.Equal(1, _pastes);
        Assert.Equal(VoiceFallbackStatus.NotNeeded, result.Fallback);
        _restores.Dequeue()();
        Assert.Equal("原内容", _clipboard.Text);
    }

    private sealed class ClipboardStub : IClipboardAccess
    {
        public uint Sequence { get; private set; } = 20;
        public string Text { get; private set; } = "原内容";
        public int Writes { get; private set; }
        public bool Busy { get; set; }
        public bool SnapshotUnpreservable { get; set; }
        public bool HasOwner { get; set; } = true;
        public bool PrepareForWrite() => HasOwner;
        public bool PartialRestoreOnce { get; set; }
        public Action? BeforeOpen { get; set; }
        public Action? AfterWrite { get; set; }
        private string _saved = string.Empty;

        public void UserCopy(string text)
        {
            Text = text;
            Sequence++;
        }

        public bool TryWriteTextWithSnapshot(string text, uint expectedSequence,
            ClipboardPasteLease? previousLease, out ClipboardPasteLease? lease, out ClipboardWriteFailure failure)
        {
            lease = null;
            failure = ClipboardWriteFailure.None;
            BeforeOpen?.Invoke();
            if (Busy)
            {
                failure = ClipboardWriteFailure.Unavailable;
                return false;
            }
            if (expectedSequence != Sequence)
            {
                failure = ClipboardWriteFailure.SequenceChanged;
                return false;
            }
            if (SnapshotUnpreservable)
            {
                failure = ClipboardWriteFailure.SnapshotUnpreservable;
                return false;
            }
            if (previousLease?.Sequence != Sequence) _saved = Text;
            UserCopy(text);
            Writes++;
            lease = new(null, Sequence);
            AfterWrite?.Invoke();
            return true;
        }

        public ClipboardRestoreStatus RestoreSnapshotIfUnchanged(ClipboardPasteLease lease, out uint sequence)
        {
            sequence = Sequence;
            if (Sequence != lease.Sequence) return ClipboardRestoreStatus.Replaced;
            if (PartialRestoreOnce)
            {
                PartialRestoreOnce = false;
                UserCopy("只还原了部分格式");
                sequence = Sequence;
                return ClipboardRestoreStatus.Retry;
            }
            UserCopy(_saved);
            sequence = Sequence;
            return ClipboardRestoreStatus.Restored;
        }
    }
}
