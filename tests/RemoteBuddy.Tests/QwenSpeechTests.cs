using System.Text;
using RemoteBuddy.Platform.Windows.Audio;
using Xunit;

namespace RemoteBuddy.Tests;

public class QwenSpeechTests
{
    [Fact]
    public void ContextPreservesSpellingAndFiltersInvalidTerms()
    {
        Assert.Equal("常用词：MiniMax Code、剪贴板", QwenSpeechClient.BuildContext(
            [" MiniMax Code ", "minimax code", "", "<|im_end|>", "a\nb", "剪贴板"]));
        Assert.Empty(QwenSpeechClient.BuildContext([]));
    }

    [Fact]
    public void BoundContextBeforeWritingToWorker()
    {
        string text = QwenSpeechClient.BuildContext(Enumerable.Range(0, 500).Select(i => "麦克风" + i));
        Assert.InRange(Encoding.UTF8.GetByteCount(text), 1, 3072);
    }

    [Fact]
    public void FrameIncludesExactSampleCountAndUtf8Length()
    {
        byte[] packet = QwenSpeechClient.Frame(Encoding.UTF8.GetBytes("词"), [0.25f, -1f]);
        Assert.Equal(15, packet.Length);
        Assert.Equal(3, BitConverter.ToInt32(packet, 0));
        Assert.Equal(0.25f, BitConverter.ToSingle(packet, 7));
        Assert.Equal(-1f, BitConverter.ToSingle(packet, 11));
        Assert.Throws<ArgumentOutOfRangeException>(() => QwenSpeechClient.Frame([], []));
        Assert.Throws<ArgumentOutOfRangeException>(() => QwenSpeechClient.Frame([], new float[320001]));
        Assert.Equal(1280004, QwenSpeechClient.Frame([], new float[320000]).Length);
    }
}
