namespace LarisVMS.Core.Entities;

/// <summary>
/// The path one named person walked past one camera, copied from a face's tracked object
/// (DetectedObject.Path, SceneHeat.FormatPath) so Activity → Scene → Show their paths still has it
/// after the footage, and the face and object with it, are gone. Kept in step with the face by
/// PersonActivityRollupService while the face exists (named, moved, merged, or unlinked later); after
/// that it stays as it was. Merging people moves the rows to the person kept; deleting a person deletes
/// theirs. Kept as long as the activity history (Activity.HistoryDays).
/// </summary>
public class PersonPath
{
    public long Id { get; set; }
    /// <summary>The face it was copied from. Not a foreign key: the face may age out first.</summary>
    public long FaceId { get; set; }
    public Guid CameraId { get; set; }
    public Guid PersonId { get; set; }
    public DateTime AtUtc { get; set; }
    public string Path { get; set; } = "";
}
