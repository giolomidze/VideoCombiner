namespace VideoCombinerGUI.Tests;

public class OutputFormatTests
{
    [Fact]
    public void GetDefaultExtension_AllMov_ReturnsMov()
    {
        Assert.Equal(".mov", OutputFormat.GetDefaultExtension([@"C:\v\a.MOV", @"C:\v\b.mov"]));
    }

    [Theory]
    [InlineData(".mkv")]
    [InlineData(".webm")]
    [InlineData(".avi")]
    [InlineData(".mp4")]
    public void GetDefaultExtension_SameExtension_ReturnsIt(string ext)
    {
        Assert.Equal(ext, OutputFormat.GetDefaultExtension(["a" + ext, "b" + ext]));
    }

    [Fact]
    public void GetDefaultExtension_MixedExtensions_ReturnsMp4()
    {
        Assert.Equal(".mp4", OutputFormat.GetDefaultExtension(["a.mov", "b.mp4"]));
    }

    [Fact]
    public void GetDefaultExtension_UnsupportedExtension_ReturnsMp4()
    {
        Assert.Equal(".mp4", OutputFormat.GetDefaultExtension(["a.flv", "b.flv"]));
    }

    [Fact]
    public void GetDefaultExtension_Empty_ReturnsMp4()
    {
        Assert.Equal(".mp4", OutputFormat.GetDefaultExtension([]));
    }

    [Fact]
    public void GetFilterIndex_PointsAtMatchingFilterEntry()
    {
        var entries = OutputFormat.BuildSaveDialogFilter().Split('|');

        foreach (var (ext, _) in OutputFormat.SupportedOutputFormats)
        {
            var index = OutputFormat.GetFilterIndex(ext);
            // Each filter entry is a "description|pattern" pair; FilterIndex is 1-based.
            Assert.Equal("*" + ext, entries[(index - 1) * 2 + 1]);
        }
    }

    [Fact]
    public void GetFilterIndex_IsCaseInsensitive()
    {
        Assert.Equal(OutputFormat.GetFilterIndex(".mov"), OutputFormat.GetFilterIndex(".MOV"));
    }

    [Fact]
    public void BuildSaveDialogFilter_EndsWithAllFiles()
    {
        Assert.EndsWith("|All files (*.*)|*.*", OutputFormat.BuildSaveDialogFilter());
    }
}
