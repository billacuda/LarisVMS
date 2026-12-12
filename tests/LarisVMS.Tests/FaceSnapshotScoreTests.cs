using LarisVMS.Vision.Detection;

namespace LarisVMS.Tests;

public class FaceSnapshotScoreTests
{
    [Fact]
    public void AnyFaceBeatsNothingStaged()
    {
        Assert.True(new FaceSnapshotScore(Recognized: false, Quality: 0.2).Beats(null));
    }

    [Fact]
    public void RecognizedBeatsUnknownEvenAtLowerQuality()
    {
        var unknown = new FaceSnapshotScore(false, 0.9);
        var recognized = new FaceSnapshotScore(true, 0.3);

        Assert.True(recognized.Beats(unknown));
        Assert.False(unknown.Beats(recognized));
    }

    [Fact]
    public void SameTierNeedsAClearlyBetterQuality()
    {
        var staged = new FaceSnapshotScore(true, 0.50);

        Assert.False(new FaceSnapshotScore(true, 0.52).Beats(staged)); // within the margin: no re-crop
        Assert.True(new FaceSnapshotScore(true, 0.60).Beats(staged));
        Assert.False(new FaceSnapshotScore(true, 0.40).Beats(staged));
    }

    [Fact]
    public void UnionCoversBothBoxesAndStaysInTheFrame()
    {
        var a = new NormalizedBox(0.1, 0.2, 0.2, 0.2);
        var b = new NormalizedBox(0.9, 0.5, 0.3, 0.6);

        var u = a.Union(b);

        Assert.Equal(0.1, u.X, 6);
        Assert.Equal(0.2, u.Y, 6);
        Assert.Equal(0.9, u.W, 6); // right edge clamped to 1
        Assert.Equal(0.8, u.H, 6); // bottom edge clamped to 1
    }
}
