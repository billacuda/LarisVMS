using Microsoft.EntityFrameworkCore;
using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Data;
using LarisVMS.Infrastructure.Services;

namespace LarisVMS.Tests;

/// <summary>
/// A person's page keeps its charts after the footage (and the faces with it) is gone: the activity
/// history fills in what the kept faces no longer show, without counting a still-kept face twice.
/// </summary>
public class PersonStatsHistoryTests
{
    private static readonly Guid Camera = Guid.NewGuid();

    private static async Task<(ApplicationDbContext Db, FaceService Faces, Guid Person)> WorldAsync()
    {
        var db = new ApplicationDbContext(new DbContextOptionsBuilder<ApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var person = new Person { Id = Guid.NewGuid(), Name = "Moose", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow };
        db.People.Add(person);
        await db.SaveChangesAsync();
        return (db, new FaceService(db, null!, null!), person.Id);
    }

    private static PersonActivityHourly Hour(Guid person, DateTime hourUtc, int count) => new()
    {
        CameraId = Camera, HourUtc = hourUtc, PersonId = person, Count = count, Cols = 4, Rows = 4, Cells = [],
    };

    [Fact]
    public async Task HoursWhoseFacesAgedOut_StillCount()
    {
        var (db, faces, person) = await WorldAsync();
        var old = new DateTime(2026, 11, 28, 4, 0, 0, DateTimeKind.Utc);
        db.PersonActivityHourly.Add(Hour(person, old, 3));
        await db.SaveChangesAsync();

        var stats = await faces.GetStatsAsync(person, null, null, null);

        Assert.Equal(3, stats.Total);
        Assert.Equal(0, stats.FaceCount);
        Assert.Equal(3, stats.TimesUtc.Count);
        Assert.All(stats.TimesUtc, t => Assert.Equal(old.AddMinutes(30), t));
        Assert.Equal(3, Assert.Single(stats.Cameras).Count);
    }

    [Fact]
    public async Task AnHourWithItsFacesStillKept_IsNotCountedTwice()
    {
        var (db, faces, person) = await WorldAsync();
        var hour = new DateTime(2026, 12, 19, 19, 0, 0, DateTimeKind.Utc);
        // Two passes rolled up; one face of that hour is still kept, the other aged out.
        db.PersonActivityHourly.Add(Hour(person, hour, 2));
        db.Faces.Add(new Face { CameraId = Camera, AtUtc = hour.AddMinutes(12), PersonId = person, Quality = 0.9, DetectorScore = 0.9 });
        // A face newer than the rollup.
        db.Faces.Add(new Face { CameraId = Camera, AtUtc = hour.AddHours(2), PersonId = person, Quality = 0.9, DetectorScore = 0.9 });
        await db.SaveChangesAsync();

        var stats = await faces.GetStatsAsync(person, null, null, null);

        Assert.Equal(3, stats.Total);
        Assert.Equal(2, stats.FaceCount);
        Assert.Equal(hour.AddMinutes(12), stats.FirstSeenUtc);
        Assert.Equal(hour.AddHours(2), stats.LastSeenUtc);
    }

    [Fact]
    public async Task HistoryOnOtherCameras_IsLeftOut()
    {
        var (db, faces, person) = await WorldAsync();
        db.PersonActivityHourly.Add(Hour(person, new DateTime(2026, 11, 28, 4, 0, 0, DateTimeKind.Utc), 3));
        await db.SaveChangesAsync();

        var stats = await faces.GetStatsAsync(person, [Guid.NewGuid()], null, null);

        Assert.Equal(0, stats.Total);
    }
}
