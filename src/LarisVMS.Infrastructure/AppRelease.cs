using LarisVMS.Core.Entities;
using LarisVMS.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace LarisVMS.Infrastructure;

/// <summary>
/// The release this build is, and its one-line notes, recorded in AppVersions at startup (and by the
/// setup wizard). Bump it with every release, alongside CHANGELOG.md and each project's
/// &lt;Version&gt; — tools\VersionGuard.ps1 refuses a release where they disagree. Until 0.218.0 this
/// was a data-only BumpVersionX_Y_Z migration per release; those stay as history, but a row
/// written from code works the same on every database server instead of needing one migration each.
/// </summary>
public static class AppRelease
{
    public const string Version = "0.224.0";

    public const string Notes = "Added: face detection and recognition, a People page to name and manage the people seen, face alerts, names on snapshots and live video, activity by person, and object detection on an Intel NPU, Google Coral Edge TPU, or Hailo-8 module. Fixed: \"Object\" listed twice in the snapshot widget, and MSI upgrades asking again for the registration key and certificate password.";

    /// <summary>Adds this release's AppVersions row unless it's already there. Idempotent.</summary>
    public static async Task EnsureRecordedAsync(ApplicationDbContext db, CancellationToken ct = default)
    {
        var v = System.Version.Parse(Version);
        if (await db.AppVersions.AnyAsync(a => a.Major == v.Major && a.Minor == v.Minor && a.Patch == v.Build, ct))
            return;
        db.AppVersions.Add(new AppVersion
        {
            Major = v.Major,
            Minor = v.Minor,
            Patch = v.Build,
            ReleasedAt = DateTime.UtcNow,
            Notes = Notes
        });
        await db.SaveChangesAsync(ct);
    }
}
