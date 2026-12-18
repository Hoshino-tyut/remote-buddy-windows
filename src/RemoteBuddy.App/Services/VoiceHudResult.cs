// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.Core.Bluetooth;

namespace RemoteBuddy.App.Services;

public enum VoiceFallbackStatus
{
    NotNeeded,
    Copied,
    Failed,
    SkippedChanged
}

public enum VoiceAbortReason
{
    None,
    EngineNotReady,
    Interrupted,
    ProcessingFailed
}

/// <summary>只给浮层投递状态。试说向导通过单独的回调接收识别文本。</summary>
public readonly record struct VoiceHudResult(
    long OperationId,
    VoiceInputOutcome Outcome,
    SpeechEmptyReason EmptyReason = SpeechEmptyReason.None,
    VoiceFallbackStatus Fallback = VoiceFallbackStatus.NotNeeded,
    bool QuickRelease = false,
    bool EnterExpected = false,
    bool EnterSent = false,
    VoiceAbortReason AbortReason = VoiceAbortReason.None);
