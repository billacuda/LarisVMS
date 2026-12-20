using Microsoft.EntityFrameworkCore;
using LarisVMS.Core;
using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Tests;

/// <summary>
/// A named person's walked paths are copied into PersonPath, so Activity → Scene → Show their paths
/// still draws them after the footage, the face, and its tracked object are gone. The copy follows the
/// face while it exists (moved to someone else, or no longer on a named person) and stays as it was after.
/// </summary>
public class PersonPathKeepTests
{
    private static readonly Guid Camera = Guid.NewGuid();
    private static readonly DateTime Hour = new(2026, 12, 19, 19, 0, 0, DateTimeKind.Utc);
    private static readonly string Walk = SceneHeat.FormatPath([(0.1f, 0.2f), (0.5f, 0.5f), (0.9f, 0.8f)]);

    private static ApplicationDbContext Db() => new(new DbContextOptionsBuilder<ApplicationDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);

    private static Person Named(ApplicationDbContext db, string? name)
    {
        var p = new Person { Id = Guid.NewGuid(), Name = name, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.People.Add(p);
        return p;
    }

    private static Face Seen(ApplicationDbContext db, Person person, string? path = null)
    {
        var obj = new DetectedObject { CameraId = Camera, Label = "Person", FirstSeenUtc = Hour, LastSeenUtc = Hour, Path = path ?? Walk };
        db.DetectedObjects.Add(obj);
        var face = new Face { CameraId = Camera, AtUtc = Hour.AddMinutes(5), PersonId = person.Id, DetectedObject = obj, Quality = 0.9, DetectorScore = 0.9 };
        db.Faces.Add(face);
        return face;
    }

    private static Task SyncAsync(ApplicationDbContext db) =>
        new PersonActivityRollupService(db).SyncPathsAsync(Hour, Hour.AddHours(1), null, CancellationToken.None);

    [Fact]
    public async Task ANamedFacesPath_IsKept_AfterTheFaceIsGone()
    {
        var db = Db();
        var moose = Named(db, "Moose");
        var face = Seen(db, moose);
        await db.SaveChangesAsync();

        await SyncAsync(db);
        var kept = await db.PersonPaths.AsNoTracking().SingleAsync();
        Assert.Equal((face.Id, moose.Id, Walk), (kept.FaceId, kept.PersonId, kept.Path));

        // The footage ages out: face and tracked object deleted. The next sync leaves the copy alone.
        db.Faces.Remove(face);
        db.DetectedObjects.Remove(face.DetectedObject!);
        await db.SaveChangesAsync();
        await SyncAsync(db);
        Assert.Equal(moose.Id, (await db.PersonPaths.AsNoTracking().SingleAsync()).PersonId);
    }

    [Fact]
    public async Task TheCopy_FollowsTheFace_WhileItExists()
    {
        var db = Db();
        var moose = Named(db, "Moose");
        var elk = Named(db, "Elk");
        var face = Seen(db, moose);
        await db.SaveChangesAsync();
        await SyncAsync(db);

        // Moved to someone else.
        face.PersonId = elk.Id;
        await db.SaveChangesAsync();
        await SyncAsync(db);
        Assert.Equal(elk.Id, (await db.PersonPaths.AsNoTracking().SingleAsync()).PersonId);

        // Marked Not this person: no longer anyone's path.
        face.PersonId = null;
        await db.SaveChangesAsync();
        await SyncAsync(db);
        Assert.Empty(await db.PersonPaths.ToListAsync());
    }

    [Fact]
    public async Task UnnamedPeopleAndPointlessPaths_AreNotKept()
    {
        var db = Db();
        Seen(db, Named(db, null));
        Seen(db, Named(db, "Moose"), SceneHeat.FormatPath([(0.5f, 0.5f)]));
        await db.SaveChangesAsync();

        await SyncAsync(db);

        Assert.Empty(await db.PersonPaths.ToListAsync());
    }
}
