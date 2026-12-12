namespace LarisVMS.Core.Entities;

/// <summary>An hour of one camera whose per-person activity and scene heat must be rolled up again,
/// because faces in it were named, moved, or merged after that hour was rolled up. The next rollup
/// redoes it (while the paths still exist) and removes the row.</summary>
public class FaceHeatDirtyHour
{
    public long Id { get; set; }
    public Guid CameraId { get; set; }
    public DateTime HourUtc { get; set; }
}
