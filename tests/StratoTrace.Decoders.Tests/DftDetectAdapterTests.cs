using StratoTrace.Core;

namespace StratoTrace.Decoders.Tests;

public class DftDetectAdapterTests
{
    [Theory]
    [InlineData("RS41: 0.8321", SondeType.Rs41)]
    [InlineData("RS92: 0.9014", SondeType.Rs92)]
    [InlineData("DFM9: 0.8012", SondeType.Dfm09)]
    [InlineData("M10: 0.7630", SondeType.M10)]
    [InlineData("M20: 0.7415", SondeType.M20)]
    [InlineData("IMET5: 0.7201", SondeType.Imet54)]
    [InlineData("IMET4: 0.7368", SondeType.Imet4)]
    [InlineData("LMS6: 0.6924", SondeType.Lms6)]
    [InlineData("MEISEI: 0.7123", SondeType.MeiseiIms100)]
    [InlineData("MRZ: 0.6411", SondeType.Mrz)]
    public void ParseTypeFromNativeDetectorOutput(string line, SondeType expected)
    {
        Assert.Equal(expected, DftDetectAdapter.ParseType(line));
    }

    [Fact]
    public void ParseType_ReturnsUnknown_ForUnmappedOutput()
    {
        Assert.Equal(SondeType.Unknown, DftDetectAdapter.ParseType("WXR301: 0.6300"));
    }

    [Fact]
    public void BuildsNativeTypeListAndParsesScores()
    {
        Assert.Equal("RS41,M10,DFM9", DftDetectAdapter.BuildTypeList(
            [SondeType.Rs41, SondeType.M10, SondeType.M20, SondeType.Dfm09]));

        var detection = DftDetectAdapter.ParseType("RS41: 0.8321");
        Assert.Equal(SondeType.Rs41, detection);
    }
}
