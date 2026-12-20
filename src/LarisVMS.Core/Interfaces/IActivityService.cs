using LarisVMS.Core.Dtos;

namespace LarisVMS.Core.Interfaces;

/// <summary>Activity heatmaps — when, by time of day, each type of event happens.</summary>
public interface IActivityService
{
    /// <summary>One camera's heatmap, or all cameras combined when cameraId is null. Accessible is the
    /// viewer's CameraAccess Playback set (null = unrestricted): a camera outside it returns null, and
    /// the combined heatmap only counts cameras inside it.
    ///
    /// Range is "24h", "7d", "30d", "90d" or "1y". View is "pattern" (day of week × hour, the default)
    /// or "calendar" (each day × hour; 30 days and up only). Selection holds event-type keys ("Animal")
    /// and label keys ("Animal:cat"); null or empty means the default (everything but plain motion).</summary>
    Task<ActivityHeatmapDto?> GetHeatmapAsync(Guid? cameraId, IReadOnlySet<Guid>? accessible, string? range, string? view,
        IReadOnlyList<string>? selection, CancellationToken ct = default);

    /// <summary>The speed heatmap: speed-trap measurements for one camera (or every accessible
    /// camera when cameraId is null), folded the same way as the event heatmap. Metric is "avg",
    /// "max", "over" or "count"; trapIds narrows to those traps (empty = all). Null when the camera
    /// doesn't exist or isn't accessible.</summary>
    Task<SpeedHeatmapDto?> GetSpeedHeatmapAsync(Guid? cameraId, IReadOnlySet<Guid>? accessible, string? range, string? view,
        string? metric, IReadOnlyList<string>? trapIds, CancellationToken ct = default);

    /// <summary>The scene heatmap: where in the picture objects moved (source "objects"; categories
    /// narrows to Human/Vehicle/Animal/Object, empty = all) or where grid motion happened (source
    /// "motion") over the range, optionally only between <paramref name="fromHour"/> and
    /// <paramref name="toHour"/> in the camera's local time (wrapping past midnight). Null when the
    /// camera doesn't exist or isn't accessible.</summary>
    Task<SceneHeatDto?> GetSceneHeatAsync(Guid cameraId, IReadOnlySet<Guid>? accessible, string? range, string? source,
        IReadOnlyList<string>? categories, int? fromHour, int? toHour, CancellationToken ct = default);

    /// <summary>Faces: the event heatmap for only these named people — one event type per person,
    /// from PersonActivityHourly plus the hours since its last rollup. Callers check Faces.View.</summary>
    Task<ActivityHeatmapDto?> GetPersonHeatmapAsync(Guid? cameraId, IReadOnlySet<Guid>? accessible, string? range, string? view,
        IReadOnlyCollection<Guid> personIds, CancellationToken ct = default);

    /// <summary>Faces: the scene heatmap of where these named people walked.</summary>
    Task<SceneHeatDto?> GetPersonSceneHeatAsync(Guid cameraId, IReadOnlySet<Guid>? accessible, string? range,
        IReadOnlyCollection<Guid> personIds, int? fromHour, int? toHour, CancellationToken ct = default);

    /// <summary>Faces: the actual paths these named people walked on this camera (kept as long as the
    /// activity history, past the footage: PersonPath), newest first, at most <paramref name="max"/>.</summary>
    Task<PersonPathsDto?> GetPersonPathsAsync(Guid cameraId, IReadOnlySet<Guid>? accessible, string? range,
        IReadOnlyCollection<Guid> personIds, int? fromHour, int? toHour, int max, CancellationToken ct = default);
}
