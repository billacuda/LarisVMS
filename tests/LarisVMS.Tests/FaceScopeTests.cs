using Microsoft.EntityFrameworkCore;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Interfaces;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Tests;

/// <summary>
/// An editor limited to some cameras can't change people or faces seen on other cameras: renaming,
/// hiding, merging, or deleting such a person, or moving and rejecting such faces, is refused before
/// anything changes. Someone who sees every camera can do all of it.
/// </summary>
public class FaceScopeTests
{
    private static readonly Guid Mine = Guid.NewGuid();
    private static readonly Guid Theirs = Guid.NewGuid();

    private static readonly FaceActor Restricted = new("tech", "user-1", "203.0.113.5", [Mine]);

    private static (ApplicationDbContext Db, FaceService Faces) World()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        // Refused calls never reach settings or the audit log.
        return (db, new FaceService(db, null!, null!));
    }

    private static async Task<(Guid Person, long Face)> AddPersonSeenOnAsync(ApplicationDbContext db, Guid camera, string? name = null)
    {
        var person = new Person { Id = Guid.NewGuid(), Name = name, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.People.Add(person);
        var face = new Face { CameraId = camera, AtUtc = DateTime.UtcNow, PersonId = person.Id, Quality = 0.9, DetectorScore = 0.9 };
        db.Faces.Add(face);
        await db.SaveChangesAsync();
        return (person.Id, face.Id);
    }

    [Fact]
    public async Task PersonChanges_OutsideTheEditorsCameras_AreRefused()
    {
        var (db, faces) = World();
        var (theirs, theirFace) = await AddPersonSeenOnAsync(db, Theirs, "Moose");
        var (mine, _) = await AddPersonSeenOnAsync(db, Mine);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.RenameAsync(theirs, "Elk", Restricted));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.SetHiddenAsync(theirs, true, Restricted));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.SetCoverAsync(theirs, theirFace, Restricted));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.DeleteAsync(theirs, Restricted));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.MergeAsync(mine, [theirs], Restricted));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.MergeAsync(theirs, [mine], Restricted));

        var person = await db.People.AsNoTracking().SingleAsync(p => p.Id == theirs);
        Assert.Equal("Moose", person.Name);
        Assert.False(person.IsHidden);
        Assert.Equal(2, await db.People.CountAsync());
    }

    [Fact]
    public async Task AFaceOnAnotherCamera_CantBeMovedOrRejected()
    {
        var (db, faces) = World();
        var (theirs, theirFace) = await AddPersonSeenOnAsync(db, Theirs);
        var (mine, myFace) = await AddPersonSeenOnAsync(db, Mine);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.MoveFacesAsync([theirFace], mine, Restricted));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.RejectFacesAsync([theirFace, myFace], Restricted));
        // Their own face can't be moved onto someone seen on another camera either.
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.MoveFacesAsync([myFace], theirs, Restricted));

        Assert.Equal(theirs, (await db.Faces.AsNoTracking().SingleAsync(f => f.Id == theirFace)).PersonId);
        Assert.Equal(mine, (await db.Faces.AsNoTracking().SingleAsync(f => f.Id == myFace)).PersonId);
    }

    [Fact]
    public async Task APersonAlsoSeenOnAnotherCamera_IsOutOfScope()
    {
        var (db, faces) = World();
        var (both, _) = await AddPersonSeenOnAsync(db, Mine, "Moose");
        db.Faces.Add(new Face { CameraId = Theirs, AtUtc = DateTime.UtcNow, PersonId = both });
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => faces.DeleteAsync(both, Restricted));
        Assert.Equal(2, await db.Faces.CountAsync());
    }

    [Fact]
    public async Task AnEditorWithTheCamera_CanRename()
    {
        var (db, faces) = World();
        var (mine, _) = await AddPersonSeenOnAsync(db, Mine, "Moose");
        // Renaming to the same name changes nothing, so it never reaches the audit log here.
        await faces.RenameAsync(mine, "Moose", Restricted);
        Assert.Equal("Moose", (await db.People.AsNoTracking().SingleAsync(p => p.Id == mine)).Name);
    }
}
