// Copyright (C) 2026 Remote Buddy Contributors
// SPDX-License-Identifier: GPL-3.0-only

using RemoteBuddy.App.Services;
using Xunit;

namespace RemoteBuddy.Tests;

public sealed class ClipboardSnapshotTests
{
    private const uint CfBitmap = 2;
    private const uint CfDib = 8;
    private const uint CfPalette = 9;
    private const uint CfEnhMetafile = 14;
    private const uint CfDibV5 = 17;
    private const uint RegisteredPng = 0xC000;

    [Fact]
    public void DibV5DuplicateIsSkippedWhenDibPresent()
    {
        var formats = new[] { CfDib, CfDibV5, RegisteredPng };
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            formats,
            format => format switch
            {
                CfDib => new byte[10],
                CfDibV5 => new byte[20],
                RegisteredPng => new byte[30],
                _ => null
            },
            out var snapshot);

        Assert.True(ok);
        Assert.NotNull(snapshot);
        Assert.Equal(new[] { CfDib, RegisteredPng }, snapshot!.Entries.Select(e => e.Format).ToArray());
    }

    [Fact]
    public void DibV5IsKeptWhenDibIsMissing()
    {
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            new[] { CfDibV5, CfBitmap, CfPalette },
            format => format == CfDibV5 ? new byte[20] : null,
            out var snapshot);

        Assert.True(ok);
        Assert.Equal(new[] { CfDibV5 }, snapshot!.Entries.Select(e => e.Format).ToArray());
    }

    [Fact]
    public void UnsupportedHandleFormatIsSkippedAndOthersPreserved()
    {
        var skipped = new List<string>();
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            new[] { CfEnhMetafile, CfDib },
            format => format == CfDib ? new byte[10] : throw new InvalidOperationException("should not read"),
            out var snapshot,
            reportSkipped: skipped.Add);

        Assert.True(ok);
        Assert.Equal(new[] { CfDib }, snapshot!.Entries.Select(e => e.Format).ToArray());
        Assert.Single(skipped);
    }

    [Fact]
    public void NothingPreservableReturnsFalse()
    {
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            new[] { CfEnhMetafile },
            _ => null,
            out var snapshot);

        Assert.False(ok);
        Assert.Null(snapshot);
    }

    [Fact]
    public void BitmapWithoutDibFallsBackToFalse()
    {
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            new[] { CfBitmap },
            _ => new byte[10],
            out var snapshot);

        Assert.False(ok);
        Assert.Null(snapshot);
    }

    [Fact]
    public void FormatOverBudgetIsSkippedAndSmallerFormatsSurvive()
    {
        var skipped = new List<string>();
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            new[] { CfDib, RegisteredPng },
            format => format == CfDib ? new byte[80] : new byte[20],
            out var snapshot,
            maxBytes: 50,
            reportSkipped: skipped.Add);

        Assert.True(ok);
        Assert.Equal(new[] { RegisteredPng }, snapshot!.Entries.Select(e => e.Format).ToArray());
        Assert.Single(skipped);
    }

    [Fact]
    public void EmptyClipboardProducesEmptySnapshot()
    {
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            Array.Empty<uint>(),
            _ => null,
            out var snapshot);

        Assert.True(ok);
        Assert.NotNull(snapshot);
        Assert.Empty(snapshot!.Entries);
    }

    [Fact]
    public void LargeScreenshotExceedingOld32MbLimitNowFits()
    {
        // Regression: a 2542x1600 phone screenshot used to be DIB + DIBV5 + PNG and
        // crossed the old 32MB snapshot budget, aborting the entire voice insertion.
        byte[] largeDib = new byte[36 * 1024 * 1024];
        var ok = Win32ClipboardAccess.TryCaptureSnapshotFromFormats(
            new[] { CfDib, RegisteredPng },
            format => format == CfDib ? largeDib : new byte[30],
            out var snapshot);

        Assert.True(ok);
        Assert.Equal(new[] { CfDib, RegisteredPng }, snapshot!.Entries.Select(e => e.Format).ToArray());
    }
}
