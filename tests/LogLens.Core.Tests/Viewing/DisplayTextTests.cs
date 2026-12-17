using LogLens.Core.Viewing;

namespace LogLens.Core.Tests.Viewing;

public sealed class DisplayTextTests
{
    [Fact]
    public void ForDisplay_MapsC0AndDel_KeepsTab() =>
        Assert.Equal("␀a␛b\tc␡", DisplayText.ForDisplay("\0a\u001Bb\tc\u007F"));

    [Fact]
    public void ForDisplay_MapsWholeC0Range()
    {
        for (int c = 0; c < 0x20; c++)
        {
            string expected = c == '\t' ? "\t" : ((char)(0x2400 + c)).ToString();
            Assert.Equal(expected, DisplayText.ForDisplay(((char)c).ToString()));
        }
    }

    [Fact]
    public void ForDisplay_PlainText_ReturnsSameInstance()
    {
        const string s = "plain é 😀 ‮בידי";
        Assert.Same(s, DisplayText.ForDisplay(s));
    }

    [Fact]
    public void ForDisplay_PreservesLength()
    {
        const string s = "\u0001\u0002x\u007F\u0080\u009F";
        Assert.Equal(s.Length, DisplayText.ForDisplay(s).Length);
        Assert.EndsWith("\u0080\u009F", DisplayText.ForDisplay(s)); // C1 unchanged
    }

    [Fact]
    public void TruncationFormat_Formats() =>
        Assert.Equal(" … [line truncated: 100000 bytes]", string.Format(DisplayText.TruncationFormat, 100000));
}
