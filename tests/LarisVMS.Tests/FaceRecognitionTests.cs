using LarisVMS.Core;
using LarisVMS.Core.Enums;
using LarisVMS.Vision.Detection;
using LarisVMS.Vision.Faces;
using LarisVMS.Web.Services;

namespace LarisVMS.Tests;

/// <summary>Faces: alignment, decoders, quality, the gallery, reference-face selection, one best face
/// per track, and face alert matching.</summary>
public class FaceRecognitionTests
{
    // ── Alignment ───────────────────────────────────────────────────────────

    [Fact]
    public void Similarity_OfTheTemplateOntoItself_IsTheIdentity()
    {
        var t = FaceAlignment.Estimate(FaceAlignment.Template, FaceAlignment.Template);
        Assert.Equal(1, t.A, 4);
        Assert.Equal(0, t.B, 4);
        Assert.Equal(0, t.Tx, 3);
        Assert.Equal(0, t.Ty, 3);
    }

    [Fact]
    public void Similarity_RecoversScaleRotationAndShift()
    {
        // Landmarks at twice the size, rotated 30°, and moved: the transform back onto the template
        // maps each of them onto its template point.
        var angle = Math.PI / 6;
        var source = FaceAlignment.Template.Select(p => new PointF2(
            (float)(2 * (p.X * Math.Cos(angle) - p.Y * Math.Sin(angle)) + 300),
            (float)(2 * (p.X * Math.Sin(angle) + p.Y * Math.Cos(angle)) + 120))).ToArray();
        var t = FaceAlignment.Estimate(source, FaceAlignment.Template);
        Assert.Equal(0.5, t.Scale, 3);
        for (var i = 0; i < 5; i++)
        {
            var mapped = t.Apply(source[i]);
            Assert.Equal(FaceAlignment.Template[i].X, mapped.X, 2);
            Assert.Equal(FaceAlignment.Template[i].Y, mapped.Y, 2);
            var back = t.Invert(mapped);
            Assert.Equal(source[i].X, back.X, 1);
            Assert.Equal(source[i].Y, back.Y, 1);
        }
    }

    // ── Decoders ────────────────────────────────────────────────────────────

    [Fact]
    public void YuNet_DecodesOneFace_AtItsCell()
    {
        const int size = 32; // stride 8 → 4×4 cells
        var outputs = new Dictionary<string, float[]>
        {
            ["cls_8"] = new float[16], ["obj_8"] = new float[16], ["bbox_8"] = new float[64], ["kps_8"] = new float[160],
        };
        var cell = 1 * 4 + 2; // row 1, column 2
        outputs["cls_8"][cell] = 0.81f;
        outputs["obj_8"][cell] = 1f;
        outputs["bbox_8"][cell * 4 + 0] = 0.5f; // centre x = (2 + 0.5) * 8 = 20
        outputs["bbox_8"][cell * 4 + 1] = 0.5f; // centre y = (1 + 0.5) * 8 = 12
        outputs["bbox_8"][cell * 4 + 2] = (float)Math.Log(2); // width 16
        outputs["bbox_8"][cell * 4 + 3] = (float)Math.Log(2); // height 16
        var faces = FaceDecoders.DecodeYuNet(outputs, size, size, 0.5f);
        var face = Assert.Single(faces);
        Assert.Equal(0.9f, face.Score, 3);
        Assert.Equal(12, face.X, 2);
        Assert.Equal(4, face.Y, 2);
        Assert.Equal(16, face.Width, 2);
        Assert.Equal(5, face.Landmarks.Length);
        Assert.Equal(16, face.Landmarks[0].X, 2); // (kps 0 + column 2) * 8
    }

    [Fact]
    public void YuNet_DropsLowScores_AndOverlaps()
    {
        var outputs = new Dictionary<string, float[]>
        {
            ["cls_8"] = [0.9f, 0.9f, 0.1f, 0f], ["obj_8"] = [1f, 0.8f, 1f, 0f],
            ["bbox_8"] = new float[16], ["kps_8"] = new float[40],
        };
        // Two neighbouring cells with large boxes overlap; the weaker one goes. The third is too faint.
        for (var i = 0; i < 3; i++) { outputs["bbox_8"][i * 4 + 2] = 1.5f; outputs["bbox_8"][i * 4 + 3] = 1.5f; }
        var faces = FaceDecoders.DecodeYuNet(outputs, 16, 16, 0.5f);
        Assert.Single(faces);
    }

    [Fact]
    public void Scrfd_DecodesDistancesFromTheAnchor()
    {
        const int size = 32;
        float[] Level(int stride, int per) => new float[(size / stride) * (size / stride) * 2 * per];
        var outputs = new List<float[]>
        {
            Level(8, 1), Level(16, 1), Level(32, 1),
            Level(8, 4), Level(16, 4), Level(32, 4),
            Level(8, 10), Level(16, 10), Level(32, 10),
        };
        var anchor = (1 * 4 + 1) * 2; // cell (1,1) at stride 8, first anchor → centre (8, 8)
        outputs[0][anchor] = 0.7f;
        outputs[3][anchor * 4 + 0] = 1; outputs[3][anchor * 4 + 1] = 1;
        outputs[3][anchor * 4 + 2] = 1; outputs[3][anchor * 4 + 3] = 2;
        var face = Assert.Single(FaceDecoders.DecodeScrfd(outputs, size, size, 0.5f));
        Assert.Equal(0, face.X, 2);
        Assert.Equal(0, face.Y, 2);
        Assert.Equal(16, face.Width, 2);
        Assert.Equal(24, face.Height, 2);
    }

    // ── Quality ─────────────────────────────────────────────────────────────

    [Fact]
    public void Quality_PrefersFrontalLargeSharpFaces()
    {
        PointF2[] Frontal() => [new(30, 40), new(70, 40), new(50, 60), new(35, 80), new(65, 80)];
        PointF2[] Profile() => [new(30, 40), new(70, 40), new(72, 60), new(35, 80), new(65, 80)];
        var sharp = new float[FaceAlignment.Size * FaceAlignment.Size];
        for (var i = 0; i < sharp.Length; i++) sharp[i] = (i + i / FaceAlignment.Size) % 2 == 0 ? 0 : 255;
        var flat = new float[sharp.Length];

        var best = FaceQuality.Score(new FaceBox(0, 0, 100, 100, 0.9f, Frontal()), sharp);
        Assert.True(best > FaceQuality.Score(new FaceBox(0, 0, 100, 100, 0.9f, Profile()), sharp));
        Assert.True(best > FaceQuality.Score(new FaceBox(0, 0, 30, 30, 0.9f, Frontal()), sharp));
        Assert.True(best > FaceQuality.Score(new FaceBox(0, 0, 100, 100, 0.9f, Frontal()), flat));
    }

    [Fact]
    public void Clarity_KeepsSharpFrontalFaces_AndDropsBlurryOnes()
    {
        PointF2[] Frontal() => [new(30, 40), new(70, 40), new(50, 60), new(35, 80), new(65, 80)];
        var sharp = new float[FaceAlignment.Size * FaceAlignment.Size];
        for (var i = 0; i < sharp.Length; i++) sharp[i] = (i + i / FaceAlignment.Size) % 2 == 0 ? 0 : 255;
        var flat = new float[sharp.Length];

        // A sharp, front-on face at the smallest kept size (40 px) passes the default bar; the same
        // face blurred doesn't.
        Assert.True(FaceSettings.IsClear(FaceQuality.Score(new FaceBox(0, 0, 40, 40, 0.9f, Frontal()), sharp), FaceSettings.DefaultMinClarity));
        Assert.False(FaceSettings.IsClear(FaceQuality.Score(new FaceBox(0, 0, 40, 40, 0.9f, Frontal()), flat), FaceSettings.DefaultMinClarity));
    }

    [Fact]
    public void Plausible_AcceptsAFaceLayout_AndRejectsTheBackOfAHead()
    {
        PointF2[] Frontal() => [new(30, 40), new(70, 40), new(50, 60), new(35, 80), new(65, 80)];
        FaceBox Box(PointF2[] landmarks) => new(0, 0, 100, 100, 0.9f, landmarks);

        Assert.True(FaceQuality.IsPlausible(Box(Frontal())));
        // A profile: eyes closer together, nose out past them, still a face.
        Assert.True(FaceQuality.IsPlausible(Box([new(40, 40), new(65, 40), new(75, 60), new(45, 80), new(65, 80)])));

        // Eyes the wrong way round.
        Assert.False(FaceQuality.IsPlausible(Box([new(70, 40), new(30, 40), new(50, 60), new(35, 80), new(65, 80)])));
        // Nose above the eyes.
        Assert.False(FaceQuality.IsPlausible(Box([new(30, 60), new(70, 60), new(50, 40), new(35, 80), new(65, 80)])));
        // Mouth above the nose.
        Assert.False(FaceQuality.IsPlausible(Box([new(30, 40), new(70, 40), new(50, 75), new(35, 65), new(65, 65)])));
        // A landmark well outside the box.
        Assert.False(FaceQuality.IsPlausible(Box([new(30, 40), new(70, 40), new(50, 60), new(35, 80), new(65, 130)])));
        // Eyes almost on top of each other.
        Assert.False(FaceQuality.IsPlausible(Box([new(48, 40), new(52, 40), new(50, 60), new(35, 80), new(65, 80)])));
        // Fewer than five landmarks.
        Assert.False(FaceQuality.IsPlausible(Box([new(30, 40), new(70, 40), new(50, 60)])));
    }

    [Theory]
    [InlineData(0.35, 35, true)]
    [InlineData(0.3499, 35, false)]
    [InlineData(0.0, 0, true)]
    [InlineData(0.89, 100, false)] // the setting tops out at 90%
    [InlineData(0.9, 100, true)]
    public void IsClear_ComparesQualityWithThePercentage(double quality, double minPercent, bool expected) =>
        Assert.Equal(expected, FaceSettings.IsClear(quality, minPercent));

    [Theory]
    [InlineData(16, 40)]
    [InlineData(40, 40)]
    [InlineData(64, 64)]
    [InlineData(400, 120)]
    public void MinFaceSize_IsHeldBetween40And120(int stored, int expected) =>
        Assert.Equal(expected, FaceSettings.ClampMinFacePx(stored));

    // ── Gallery ─────────────────────────────────────────────────────────────

    private static float[] Unit(params float[] v)
    {
        FaceSettings.Normalize(v);
        return v;
    }

    [Fact]
    public void Gallery_MatchesTheBestReference_OfEveryLook()
    {
        var gallery = new FaceGallery();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();
        // Alice merged from a daylight look and a night look: a face like either one is Alice.
        gallery.Replace("v1", "m", [
            new GalleryPerson(alice, "Alice", [Unit(1, 0, 0), Unit(0, 1, 0)]),
            new GalleryPerson(bob, "Bob", [Unit(0, 0, 1)]),
        ]);
        Assert.Equal(alice, gallery.Match(Unit(0.1f, 1, 0), "m", 0.5f)?.PersonId);
        Assert.Equal(alice, gallery.Match(Unit(1, 0.1f, 0), "m", 0.5f)?.PersonId);
        Assert.Equal(bob, gallery.Match(Unit(0, 0.1f, 1), "m", 0.5f)?.PersonId);
        Assert.Null(gallery.Match(Unit(1, 1, 1), "m", 0.9f));
        // Another recognizer's embeddings are never compared.
        Assert.Null(gallery.Match(Unit(1, 0, 0), "other", 0.5f));
    }

    // ── Reference faces ─────────────────────────────────────────────────────

    [Fact]
    public void ReferenceSelector_KeepsOneFacePerLook()
    {
        // Five near-identical daylight faces and one night face (still somewhat like them, as the same
        // person's face is), capped at two: one of each stays.
        var candidates = Enumerable.Range(0, 5)
            .Select(i => new FaceReferenceSelector.Candidate(i, Unit(1, 0.01f * i, 0), 0.9 - i * 0.01))
            .Append(new FaceReferenceSelector.Candidate(99, Unit(0.45f, 0, 0.89f), 0.3))
            .ToList();
        var kept = FaceReferenceSelector.Select(candidates, 2);
        Assert.Equal(2, kept.Count);
        Assert.Contains(99L, kept);
    }

    [Fact]
    public void ReferenceSelector_SetsAsideCopiesAndOutliers()
    {
        var candidates = new List<FaceReferenceSelector.Candidate>
        {
            new(1, Unit(1, 0.2f, 0, 0), 0.8),
            new(2, Unit(1, 0.2f, 0, 0), 0.6), // the same look saved again for another span
            new(3, Unit(1, 0, 0.3f, 0), 0.7),
            new(4, Unit(1, 0, 0, 0.4f), 0.7),
            new(5, Unit(0.8f, 0.5f, 0.3f, 0), 0.7),
            new(6, Unit(-0.3f, 0, 0, 1), 0.9), // like none of the others: the back of a head
        };
        var kept = FaceReferenceSelector.Select(candidates, 20);
        Assert.Equal(new long[] { 1, 3, 4, 5 }, kept.Order());

        // An uploaded photo is never an outlier, and wins over its own copy.
        candidates.Add(new(7, Unit(0, 0, -1, 0), 0.5, Enrolled: true));
        candidates.Add(new(8, Unit(0, 0, -1, 0), 0.9));
        Assert.Equal(new long[] { 1, 3, 4, 5, 7 }, FaceReferenceSelector.Select(candidates, 20).Order());
    }

    [Fact]
    public void ReferenceSelector_KeepsEveryone_WhenNothingIsAlike()
    {
        // No two faces agree: nothing to judge an outlier by, so none is set aside.
        var candidates = Enumerable.Range(0, 4)
            .Select(i => new FaceReferenceSelector.Candidate(i, Unit([.. Enumerable.Range(0, 4).Select(j => j == i ? 1f : 0f)]), 0.5))
            .ToList();
        Assert.Equal(4, FaceReferenceSelector.Select(candidates, 20).Count);
    }

    [Fact]
    public void ReferenceSelector_AddsVariety_OnlyWhenFullAndDifferent()
    {
        float[][] refs = [Unit(1, 0, 0)];
        Assert.True(FaceReferenceSelector.AddsVariety(Unit(1, 0, 0), refs, 1, 20));
        Assert.False(FaceReferenceSelector.AddsVariety(Unit(1, 0.01f, 0), refs, 20, 20));
        Assert.True(FaceReferenceSelector.AddsVariety(Unit(0, 1, 0), refs, 20, 20));
    }

    // ── Grouping ────────────────────────────────────────────────────────────

    [Fact]
    public void Grouping_CopiesOfOneSighting_CountOnce()
    {
        // One walk-by saved for four spans: four identical faces are one look, not a new person.
        var look = Unit(1, 0.2f, 0);
        Assert.False(FaceGrouping.IsEnoughForGroup(look, [Unit(1, 0.2f, 0), Unit(1, 0.2f, 0), Unit(1, 0.2f, 0)], 3));
        Assert.Single(FaceGrouping.DistinctLooks([look, Unit(1, 0.2f, 0)]));
        // Three real sightings, a little different each time, are.
        Assert.True(FaceGrouping.IsEnoughForGroup(look, [Unit(1, 0.3f, 0), Unit(1, 0.2f, 0.1f), Unit(1, 0.3f, 0)], 3));
    }

    [Fact]
    public void Grouping_BestPerson_UsesTheNamedBar_ForNamedPeople()
    {
        var named = Guid.NewGuid();
        var unnamed = Guid.NewGuid();
        (Guid, float[])[] refs = [(named, Unit(1, 0, 0)), (unnamed, Unit(0, 1, 0))];
        bool IsNamed(Guid id) => id == named;

        // 0.6 to the named person clears the 0.45 match bar.
        Assert.Equal(named, FaceGrouping.BestPerson(Unit(0.6f, 0, 0.8f), refs, IsNamed, 0.45, 0.5)?.PersonId);
        // 0.48 to the unnamed group falls under its 0.5 cluster bar.
        Assert.Null(FaceGrouping.BestPerson(Unit(0, 0.48f, 0.877f), refs, IsNamed, 0.45, 0.5));
        Assert.Equal(unnamed, FaceGrouping.BestPerson(Unit(0, 0.6f, 0.8f), refs, IsNamed, 0.45, 0.5)?.PersonId);
    }

    [Fact]
    public void Grouping_GroupThatMissesOneByOne_MatchesTogether()
    {
        // Each look is about 0.42 to Bill's reference (under 0.45), off in a different direction, so
        // their average is about 0.6: the group is Bill, not a new person.
        var bill = Guid.NewGuid();
        (Guid, float[])[] refs = [(bill, Unit(1, 0, 0, 0))];
        float[] a = Unit(0.42f, 0.907f, 0, 0), b = Unit(0.42f, 0, 0.907f, 0), c = Unit(0.42f, 0, 0, 0.907f);
        Assert.All(new[] { a, b, c }, e => Assert.Null(FaceGrouping.BestPerson(e, refs, _ => true, 0.45, 0.5)));
        var match = FaceGrouping.GroupMatch(a, [b, c], refs, _ => true, 0.45, 0.5);
        Assert.Equal(bill, match?.PersonId);
        Assert.True(match!.Value.Similarity > 0.55f);

        // A group of copies of one look is no steadier than the look itself.
        Assert.Null(FaceGrouping.GroupMatch(a, [Unit(0.42f, 0.907f, 0, 0)], refs, _ => true, 0.45, 0.5));
    }

    // ── One best face per track ─────────────────────────────────────────────

    private static TrackObjectBook.FaceLook Look(double quality, float[]? embedding = null, int at = 0) =>
        new(DateTime.UtcNow.AddSeconds(at), 0.1, 0.1, 0.05, 0.05, 0.9, quality, embedding, embedding is null ? null : "m", [1]);

    [Fact]
    public void TrackBook_KeepsTheBestLook_AndConfirmsUnknownAfterThreeLooks()
    {
        var book = new TrackObjectBook();
        book.Observe(1, "person", DateTime.UtcNow, 0.1, 0.1, 0.2, 0.5, 0.9);
        Assert.False(book.RecordFace(1, Look(0.5, Unit(1, 0)), null, null, null));
        Assert.False(book.RecordFace(1, Look(0.9), null, null, null)); // too small to recognize: never beats a recognized look
        Assert.False(book.RecordFace(1, Look(0.4, Unit(1, 0)), null, null, null));
        Assert.True(book.RecordFace(1, Look(0.6, Unit(1, 0)), null, null, null)); // third recognized look: unknown

        var face = Assert.Single(book.ForLabel("person", DateTime.MinValue)).Face!;
        Assert.Equal(0.6, face.Quality);
        Assert.NotNull(face.Embedding);
        Assert.Equal(3, face.Looks);
        Assert.True(face.UnknownConfirmed);
    }

    [Fact]
    public void TrackBook_KnownMatch_IsReported_AndSurvivesARejoin()
    {
        var book = new TrackObjectBook();
        var alice = Guid.NewGuid();
        book.Observe(1, "person", DateTime.UtcNow, 0.1, 0.1, 0.2, 0.5, 0.9);
        Assert.True(book.RecordFace(1, Look(0.5, Unit(1, 0)), alice, "Alice", 0.7));
        // The person walks behind a tree; the tracker sees a new track, then joins it back.
        book.Observe(2, "person", DateTime.UtcNow, 0.3, 0.1, 0.2, 0.5, 0.9);
        book.RecordFace(2, Look(0.8, Unit(1, 0)), null, null, null);
        book.Merge(2, 1);

        var face = Assert.Single(book.ForLabel("person", DateTime.MinValue)).Face!;
        Assert.Equal(alice, face.PersonId);
        Assert.Equal(0.8, face.Quality);
        Assert.Equal(2, face.Looks);
        Assert.False(face.UnknownConfirmed);
    }

    [Fact]
    public void TrackBook_PersonLeavingBeforeThreeLooks_IsUnknown()
    {
        var book = new TrackObjectBook();
        book.Observe(1, "person", DateTime.UtcNow, 0.1, 0.1, 0.2, 0.5, 0.9);
        book.RecordFace(1, Look(0.5, Unit(1, 0)), null, null, null);
        book.Prune(new HashSet<int>(), DateTime.UtcNow);
        Assert.True(Assert.Single(book.ForLabel("person", DateTime.MinValue)).Face!.UnknownConfirmed);
    }

    [Fact]
    public void WorthEmbedding_EmbedsDecentLooksUntilThree_ThenOnlyBetterOnes()
    {
        Assert.True(TrackObjectBook.WorthEmbedding((0, false, 0, true), 0.1));
        Assert.True(TrackObjectBook.WorthEmbedding((0.5, true, 1, true), 0.4));
        Assert.False(TrackObjectBook.WorthEmbedding((0.5, true, 3, true), 0.52));
        Assert.True(TrackObjectBook.WorthEmbedding((0.5, true, 3, true), 0.56));
        Assert.False(TrackObjectBook.WorthEmbedding((0.5, true, 3, false), 0.9)); // confidently known already
    }

    // ── Face alerts ─────────────────────────────────────────────────────────

    private static DetectionRule Rule(AlertConditionType condition, IReadOnlySet<Guid>? people = null, Guid? camera = null) =>
        new(Guid.NewGuid(), "r", condition, camera, null, null, null, false, null, null, null, null, null, People: people);

    private static FaceAlertEvent Face(Guid camera, Guid? person, string? name, bool unknown) =>
        new(1, camera, 1, 1, DateTime.UtcNow, person, name, unknown, 0.4, 0.4, 0.1, 0.3);

    [Fact]
    public void FaceRules_MatchKnownAndUnknown_ByPersonAndCamera()
    {
        var cam = Guid.NewGuid();
        var alice = Guid.NewGuid();
        var bob = Guid.NewGuid();

        Assert.True(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceRecognized), Face(cam, alice, "Alice", false)));
        Assert.True(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceRecognized, new HashSet<Guid> { alice }), Face(cam, alice, "Alice", false)));
        Assert.False(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceRecognized, new HashSet<Guid> { alice }), Face(cam, bob, "Bob", false)));
        Assert.False(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceRecognized), Face(cam, null, null, true)));

        Assert.True(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceUnknown), Face(cam, null, null, true)));
        Assert.False(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceUnknown), Face(cam, alice, "Alice", false)));
        Assert.False(DetectionAlertMatcher.MatchesFace(Rule(AlertConditionType.FaceUnknown, camera: Guid.NewGuid()), Face(cam, null, null, true)));
    }
}
