namespace LarisVMS.Core.Entities;

/// <summary>
/// One named person's activity on one camera for one UTC hour: how many times they were seen (tracked
/// people recognized as them), and the scene heat of their paths (SceneHeat cells, like
/// SceneHeatHourly). Kept apart from ActivityHourlyCount and SceneHeatHourly so the totals there never
/// change. Built by SceneHeatRollupService from faces with a named person; rebuilt for an hour when
/// faces in it are named, moved, or merged later (FaceHeatDirtyHour). Merging people moves the rows
/// to the person kept, so history older than the footage carries over. Kept as long as the activity
/// history (Activity.HistoryDays).
/// </summary>
public class PersonActivityHourly
{
    public long Id { get; set; }
    public Guid CameraId { get; set; }
    public Guid PersonId { get; set; }
    public DateTime HourUtc { get; set; }
    public int Count { get; set; }
    public int Cols { get; set; }
    public int Rows { get; set; }
    public byte[] Cells { get; set; } = [];
}
