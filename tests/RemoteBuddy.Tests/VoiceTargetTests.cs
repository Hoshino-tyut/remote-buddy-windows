// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.App.Services;
using RemoteBuddy.Core.Diagnostics;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class VoiceTargetTests
{
    private static readonly CommonPhraseTarget Window = new(1, 42, 1, null);
    private static readonly ElementFocus Pane = new(42, "pane", IsUnfocusedPane: true);
    private static readonly ElementFocus Editor = new(42, "a", IsFocusedEditor: true);
    private readonly TestClipboard _clipboard = new();
    private int _pastes;
    private ElementFocus _current = Editor;

    public VoiceTargetTests()
    {
        AppLogger.DefaultLogDirectoryOverride = Path.Combine(AppContext.BaseDirectory, "test-logs");
    }

    private LocalVoiceInputService CreateService(Func<CommonPhraseTarget?> capture)
    {
        var inserter = new WindowsCommonPhraseInserter(
            _clipboard, () => { _pastes++; return true; }, capture,
            target => WindowsCommonPhraseInserter.MatchesFocus(target, _current),
            (_, restore) => restore(), activateTarget: _ => false);
        return new LocalVoiceInputService(inserter, () => "测试", () => { },
            () => throw new InvalidOperationException(), sendEnterAfterInsert: false);
    }

    private async Task<VoiceInputResult> Dictate(ElementFocus first, ElementFocus next,
        bool sameWindow = true)
    {
        int reads = 0;
        var service = CreateService(() => WindowsCommonPhraseInserter.CaptureFocus(Window,
            () => ++reads == 1 ? first : next, _ => reads == 1 || sameWindow));
        var session = service.BeginSession();
        if (session.Target?.PendingEditorId is { } pending) await pending;
        service.MarkKeyReleased(session);
        return service.EndSession(session);
    }

    [Fact]
    public async Task StableCaretInsideWritableEditorResolvesUnfocusedPane()
    {
        _current = WindowsCommonPhraseInserter.CaretEditor(Pane, 42, "draft", true, false, true);
        Assert.True(_current.IsFocusedEditor);
        Assert.True((await Dictate(Pane, _current)).IsInserted);
        Assert.Equal(1, _pastes);
    }

    [Theory]
    [InlineData(43, "draft", true, false, true)]
    [InlineData(42, null, true, false, true)]
    [InlineData(42, "draft", false, false, true)]
    [InlineData(42, "draft", true, true, true)]
    [InlineData(42, "draft", true, false, false)]
    public void InvalidCaretDoesNotResolvePane(int pid, string? id, bool writable, bool password, bool inside)
    {
        Assert.Equal(Pane, WindowsCommonPhraseInserter.CaretEditor(Pane, (uint)pid, id, writable, password, inside));
    }

    [Fact]
    public async Task MovingCaretToOtherEditorOrLosingCaretBlocksPaste()
    {
        var draft = WindowsCommonPhraseInserter.CaretEditor(Pane, 42, "draft", true, false, true);
        _current = WindowsCommonPhraseInserter.CaretEditor(Pane, 42, "search", true, false, true);
        AssertFallback(await Dictate(draft, _current));
        _current = Pane;
        AssertFallback(await Dictate(Pane, draft));
    }

    [Fact]
    public async Task ColdPaneResolvesToEditorBeforeRelease()
    {
        var result = await Dictate(Pane, Editor);
        Assert.Equal(VoiceInputOutcome.Inserted, result.Outcome);
        Assert.False(result.EnterSent);
        Assert.Equal(1, _pastes);
        Assert.Equal(1, _clipboard.Restores);
    }

    [Fact]
    public async Task QuickReleaseSurvivesBrieflyUnavailableAutomationTree()
    {
        var samples = new Queue<ElementFocus>([Pane, Pane, default, Editor]);
        var service = CreateService(() => WindowsCommonPhraseInserter.CaptureFocus(Window,
            samples.Dequeue, _ => true));
        var session = service.BeginSessionWithReleasedAudio();
        await session.Target!.PendingEditorId!;

        var result = service.EndSession(session);
        Assert.True(result.IsInserted);
        Assert.Equal(1, _pastes);
        Assert.Empty(samples);
    }

    [Fact]
    public async Task UnresolvedPaneCannotAdoptEditorAtRelease()
    {
        AssertFallback(await Dictate(Pane, Pane));
    }

    [Fact]
    public async Task UnexpectedControlDuringResolutionIsNotAnEditor()
    {
        AssertFallback(await Dictate(Pane, new ElementFocus(42, Editor.RuntimeId)));
    }

    [Fact]
    public void EditorAlreadyFocusedNeedsOnlyOneReadAtCapture()
    {
        int reads = 0;
        var service = CreateService(() => WindowsCommonPhraseInserter.CaptureFocus(Window,
            () => { reads++; return Editor; }, _ => true));
        var session = service.BeginSession();
        Assert.Null(session.Target!.PendingEditorId);
        Assert.True(service.EndSession(session).IsInserted);
        Assert.Equal(1, reads);
        Assert.Equal(1, _pastes);
    }

    [Fact]
    public async Task AnotherEditorInSameWindowDoesNotReceiveDictation()
    {
        _current = Editor with { RuntimeId = "b" };
        AssertFallback(await Dictate(Pane, Editor));
    }

    [Fact]
    public async Task AlreadyLockedEditorIsNeverReplaced()
    {
        _current = Editor with { RuntimeId = "b" };
        AssertFallback(await Dictate(Editor, _current));
    }

    [Fact]
    public async Task NativeFocusChangeDuringResolutionCancelsPaste()
    {
        AssertFallback(await Dictate(Pane, Editor, sameWindow: false));
    }

    [Fact]
    public async Task EditorFromAnotherProcessCannotReplacePane()
    {
        AssertFallback(await Dictate(Pane, Editor with { ProcessId = 43 }));
    }

    [Fact]
    public async Task FocusChangeDuringClipboardWriteKeepsTextWithoutPastingTwice()
    {
        _clipboard.OnWrite = () => _current = Editor with { RuntimeId = "b" };
        var result = await Dictate(Pane, Editor);
        AssertFallback(result);
        Assert.Equal(VoiceFallbackStatus.Copied, result.Fallback);
        Assert.Equal(1u, _clipboard.Sequence);
        Assert.Equal(0, _clipboard.Restores);
    }

    [Fact]
    public void MissingTargetNeverPastesIntoArbitraryForegroundWindow()
    {
        var service = CreateService(() => null);
        AssertFallback(service.EndSession(service.BeginSession()));
    }

    private void AssertFallback(VoiceInputResult result)
    {
        Assert.Equal(VoiceInputOutcome.InsertFailed, result.Outcome);
        Assert.Equal("测试", result.Text);
        Assert.Equal(0, _pastes);
    }

    private sealed class TestClipboard : IClipboardAccess
    {
        public Action? OnWrite { get; set; }
        public int Restores { get; private set; }
        public uint Sequence { get; private set; }

        public bool TryWriteTextWithSnapshot(string text, uint expectedSequence, ClipboardPasteLease? previousLease,
            out ClipboardPasteLease? lease, out ClipboardWriteFailure failure)
        {
            failure = ClipboardWriteFailure.None;
            OnWrite?.Invoke();
            lease = new(null, ++Sequence);
            return true;
        }

        public ClipboardRestoreStatus RestoreSnapshotIfUnchanged(ClipboardPasteLease lease, out uint sequence)
        {
            Restores++;
            sequence = ++Sequence;
            return ClipboardRestoreStatus.Restored;
        }
    }
}
