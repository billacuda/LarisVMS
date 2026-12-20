using Microsoft.EntityFrameworkCore;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Tests;

/// <summary>
/// Person names are unique, ignoring case: renaming someone to a name another person has is refused
/// (merge them instead), and keeping a person's own name is not a clash.
/// </summary>
public class PersonNameTests
{
    private static (ApplicationDbContext Db, FaceService Faces) World()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        // The refused and unchanged paths never reach settings or the audit log.
        return (db, new FaceService(db, null!, null!));
    }

    private static async Task<Guid> AddPersonAsync(ApplicationDbContext db, string? name)
    {
        var person = new Person { Id = Guid.NewGuid(), Name = name, CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.People.Add(person);
        await db.SaveChangesAsync();
        return person.Id;
    }

    [Fact]
    public async Task Rename_ToAnotherPersonsName_IgnoringCase_IsRefused()
    {
        var (db, faces) = World();
        await AddPersonAsync(db, "Moose");
        var other = await AddPersonAsync(db, null);

        var ex = await Assert.ThrowsAsync<PersonNameTakenException>(() => faces.RenameAsync(other, "  moose ", "admin"));
        Assert.Equal("moose", ex.Name);
        Assert.Null((await db.People.AsNoTracking().SingleAsync(p => p.Id == other)).Name);
    }

    [Fact]
    public async Task Rename_ToTheirOwnName_IsNotAClash()
    {
        var (db, faces) = World();
        var moose = await AddPersonAsync(db, "Moose");

        await faces.RenameAsync(moose, " Moose ", "admin");

        Assert.Equal("Moose", (await db.People.AsNoTracking().SingleAsync(p => p.Id == moose)).Name);
    }
}
