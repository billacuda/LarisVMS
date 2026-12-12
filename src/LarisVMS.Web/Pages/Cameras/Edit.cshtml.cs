using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using LarisVMS.Core.Localization;
using LarisVMS.Core;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Entities;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Interfaces;

namespace LarisVMS.Web.Pages.Cameras;

[Authorize("Cameras.Edit")]
[LarisVMS.Web.Auth.RequireCameraConfigure]
public class EditModel(ICameraService cameraService, INodeService nodeService,
    ISettingsResolver settings, IZoneService zoneService, IEventTagRuleService eventTagRuleService,
    IScheduleWindowService scheduleWindowService, IAuditService auditService, IFootageKeyService footageKeys) : PageModel
{
    /// <summary>Storage.Encrypt for this camera: "" inherits; "Off" / "Video" / "VideoAndImages".</summary>
    [BindProperty] public string EncryptOverride { get; set; } = "";
    public string EffectiveEncrypt { get; set; } = "Off";
    /// <summary>The master key exists and has been backed up — encryption can actually be used.</summary>
    public bool EncryptionReady { get; set; }

    [BindProperty] public Guid? Id { get; set; }
    [BindProperty] public string Name { get; set; } = string.Empty;
    [BindProperty] public string DeviceServiceUri { get; set; } = string.Empty;
    /// <summary>"Onvif" (the default) or "Rtsp": how a new camera is added. An existing camera's is
    /// fixed — whether it has a device service URL (Camera.IsRtspOnly).</summary>
    [BindProperty] public string ConnectionType { get; set; } = "Onvif";
    /// <summary>A camera added by RTSP URL: its stream addresses, without credentials.</summary>
    [BindProperty] public string? MainStreamUri { get; set; }
    [BindProperty] public string? SubStreamUri { get; set; }
    public bool IsRtsp => ConnectionType == "Rtsp";
    [BindProperty] public Guid? NodeId { get; set; }
    [BindProperty] public string? Username { get; set; }
    [BindProperty] public string? Password { get; set; }
    [BindProperty] public bool IsEnabled { get; set; } = true;
    [BindProperty] public decimal? QuotaGb { get; set; }
    [BindProperty] public int? RetentionDaysOverride { get; set; }
    /// <summary>Per-camera "archived for longer" — how long this camera's footage stays on the
    /// archive volume, from its original record date. Blank inherits the node/global default.</summary>
    [BindProperty] public int? ArchiveRetentionDaysOverride { get; set; }
    /// <summary>"" (blank) means inherit — same convention as every other override field here, just
    /// expressed as an empty select option instead of a blank number input.</summary>
    [BindProperty] public string RecordingModeOverride { get; set; } = "";
    [BindProperty] public int? MotionPreRollSecondsOverride { get; set; }
    [BindProperty] public int? MotionPostRollSecondsOverride { get; set; }
    [BindProperty] public int? SegmentSecondsOverride { get; set; }
    /// <summary>Object detection plan: whether this camera's node should watch it for AI object
    /// detection — a plain Camera column, not a Settings-table override (see ICameraService.UpdateAsync's
    /// own doc comment for why).</summary>
    [BindProperty] public bool AiDetectionEnabled { get; set; }
    /// <summary>Object detection plan decision 9: "" (blank) means no explicit choice — same
    /// inherit-style convention RecordingModeOverride uses, resolved dynamically node-side by
    /// NodeWorker.ResolvePrimaryMotionSource rather than defaulted here.</summary>
    [BindProperty] public string MotionDetectionSourceOverride { get; set; } = "";
    /// <summary>Detection/hardware-acceleration overhaul, pass 0 — see Camera.ServerMotionEnabled's
    /// own doc comment. A plain Camera column like AiDetectionEnabled above, not a Settings-table
    /// override. Defaults true so a brand-new camera (never loaded from the database) matches the
    /// entity's own default rather than starting unchecked.</summary>
    [BindProperty] public bool ServerMotionEnabled { get; set; } = true;
    [BindProperty] public double? ConfidenceOverride { get; set; }
    [BindProperty] public double? IouOverride { get; set; }
    /// <summary>"" (blank) means inherit — same convention as RecordingModeOverride.</summary>
    [BindProperty] public string AiDetectionStreamRoleOverride { get; set; } = "";
    /// <summary>"" (blank) means inherit, same as AiDetectionStreamRoleOverride above. Corrects a
    /// camera that misreports the shape of its detection stream — see
    /// LarisVMS.Node.DetectionOrientation.</summary>
    [BindProperty] public string AiDetectionOrientationOverride { get; set; } = "";
    /// <summary>Talk.Method for this camera: "" (blank) = inherit (Auto by default), "Auto", "Onvif",
    /// or "CameraApi" — see NodeConfigCameraDto.TalkMethod.</summary>
    [BindProperty] public string TalkMethodOverride { get; set; } = "";
    public string EffectiveTalkMethod { get; set; } = "Auto";
    /// <summary>Detection.RejectMotionJitter for this camera: "" (blank) = inherit the node/global
    /// default, "True"/"False" = force it. Same inherit convention as AiDetectionStreamRoleOverride;
    /// the values match bool.ToString() so SettingsResolver parses them back.</summary>
    [BindProperty] public string RejectMotionJitterOverride { get; set; } = "";
    /// <summary>Detection.MotionJitterPixels for this camera (1-15), or null to inherit — same
    /// nullable-override shape as ConfidenceOverride.</summary>
    [BindProperty] public int? MotionJitterPixelsOverride { get; set; }
    /// <summary>Detection.MovementMode / MovementSensitivity for this camera: "" = inherit, otherwise
    /// "Standard"/"Legacy" and "Low"/"Normal"/"High".</summary>
    [BindProperty] public string MovementModeOverride { get; set; } = "";
    [BindProperty] public string MovementSensitivityOverride { get; set; } = "";
    /// <summary>Detection.IgnoredObjects for this camera: "" = inherit, "Custom" = this camera's own
    /// list, posted through IgnoredObjectsPicker's fields. Choosing nothing stores IgnoreNothing.</summary>
    [BindProperty] public string IgnoredObjectsMode { get; set; } = "";
    /// <summary>This camera's own Detection.IgnoredObjects override (null = none), for the picker.</summary>
    public string? IgnoredObjectsOverride { get; set; }
    /// <summary>What the camera would inherit, as a readable list ("nothing" when empty).</summary>
    public string EffectiveIgnoredObjects { get; set; } = "";
    /// <summary>Detection.MaxFps for this camera, or null to inherit the node/global ceiling — same
    /// nullable-override shape as ConfidenceOverride/MotionJitterPixelsOverride. A camera that only
    /// needs to catch a parked-vehicle alert has no use for the same frame rate a busy street camera
    /// needs, and every frame above what it actually needs is wasted decode/preprocess/inference cost
    /// on this node and, for the external HTTP backend, on the far side of the network too.</summary>
    [BindProperty] public int? MaxFpsOverride { get; set; }

    /// <summary>Faces.Enabled for this camera: "" = inherit, "True"/"False" = this camera's own.</summary>
    [BindProperty] public string FaceDetectionOverride { get; set; } = "";
    public bool EffectiveFaceDetection { get; set; }
    /// <summary>Faces.Confidence for this camera, or null to inherit.</summary>
    [BindProperty] public double? FaceConfidenceOverride { get; set; }
    public double EffectiveFaceConfidence { get; set; } = LarisVMS.Core.FaceSettings.DefaultConfidence;

    public bool IsNew => Id is null;

    /// <summary>Read-only — group membership is managed on Cameras/Groups now, not here (this page
    /// used to carry an editable multi-select with its own site-conflict validation surface; moved out
    /// to keep this form to what's actually about the camera itself). Excludes the built-in "All
    /// Cameras" group (CameraGroup.AllCamerasId), same as every other "current groups" display in this
    /// app — it's true for every camera, so listing it here is noise, not information.</summary>
    public List<CameraGroup> CurrentGroups { get; set; } = [];

    public List<Node> Nodes { get; set; } = [];
    public CameraCapabilities? Capabilities { get; set; }
    public List<CameraStream> Streams { get; set; } = [];
    public string? ErrorMessage { get; set; }
    public string? ProbeMessage { get; set; }
    public int EffectiveRetentionDays { get; set; }
    public bool EffectiveArchiveEnabled { get; set; }
    public int EffectiveArchiveRetentionDays { get; set; }
    public string EffectiveRecordingMode { get; set; } = "Continuous";
    public int EffectiveMotionPreRollSeconds { get; set; }
    public int EffectiveMotionPostRollSeconds { get; set; }
    public int EffectiveSegmentSeconds { get; set; }
    public double EffectiveConfidence { get; set; }
    public double EffectiveIou { get; set; }
    public string EffectiveAiDetectionStreamRole { get; set; } = "Sub";
    public string EffectiveAiDetectionOrientation { get; set; } = "Auto";
    public bool EffectiveRejectMotionJitter { get; set; }
    public int EffectiveMotionJitterPixels { get; set; } = 3;
    public string EffectiveMovementMode { get; set; } = "Standard";
    public string EffectiveMovementSensitivity { get; set; } = "Normal";
    public int EffectiveMaxFps { get; set; } = 7;
    /// <summary>Whether this camera has at least one enabled ServerMotion zone — Motion mode does
    /// nothing without one (NodeWorker falls back to recording everything, logging a warning) so
    /// the Edit page can surface that up front instead of the operator discovering it in node logs.</summary>
    public bool HasServerMotionZone { get; set; }
    /// <summary>Same "surface the gap up front" reasoning as HasServerMotionZone, for Event mode:
    /// it does nothing without at least one enabled EventTagRule with DrivesRecording checked.</summary>
    public bool HasDrivingEventRule { get; set; }
    /// <summary>Same reasoning again, for Schedule mode: it fails open (keeps everything) with no
    /// window configured, same as the other two gaps above.</summary>
    public bool HasScheduleWindow { get; set; }
    public long StorageUsedBytes { get; set; }

    /// <summary>How many distinct physical sensors the last probe found on this device. Only set by
    /// OnPostProbeAsync (a probe is the only thing that reports it); >1 is what offers the
    /// split-into-per-lens-cameras action. Zero on a normal page load, which simply hides the offer
    /// rather than claiming the device has no channels.</summary>
    public int DetectedChannelCount { get; set; }

    /// <summary>Set when this camera is already pinned to one lens of a multi-sensor device — the
    /// page shows which channel it covers instead of re-offering the split.</summary>
    public string? VideoSourceToken { get; set; }

    /// <summary>The vendor plugin auto-detected for this camera's make/model, if any — resolved from
    /// the stored key so the page shows the provider's own name and summary rather than a raw slug.
    /// Null both for cameras that need nothing and for a key no registered provider claims.</summary>
    public ICameraIntegrationProvider? Integration => CameraIntegrations.ByKey(IntegrationKey);

    public string? IntegrationKey { get; set; }

    public async Task<IActionResult> OnGetAsync(Guid? id, string? deviceServiceUri, string? suggestedName)
    {
        Nodes = await nodeService.ListAsync();
        Id = id;

        if (id is not null)
        {
            var camera = await cameraService.GetAsync(id.Value);
            if (camera is null) return Redirect("/Cameras");

            Name = camera.Name;
            DeviceServiceUri = camera.DeviceServiceUri;
            CurrentGroups = camera.Groups.Where(g => g.Id != CameraGroup.AllCamerasId).OrderBy(g => g.Name).ToList();
            NodeId = camera.NodeId;
            IsEnabled = camera.IsEnabled;
            Capabilities = camera.Capabilities;
            Streams = camera.Streams.ToList();
            LoadConnection(camera);
            QuotaGb = camera.QuotaBytes is { } q ? Math.Round(q / 1024m / 1024 / 1024, 2) : null;
            VideoSourceToken = camera.VideoSourceToken;
            IntegrationKey = camera.IntegrationKey;
            AiDetectionEnabled = camera.AiDetectionEnabled;
            MotionDetectionSourceOverride = camera.MotionDetectionSource?.ToString() ?? "";
            ServerMotionEnabled = camera.ServerMotionEnabled;

            await LoadEffectiveSettingsAsync(id.Value, camera.NodeId);
            StorageUsedBytes = (await cameraService.GetStorageUsageAsync()).GetValueOrDefault(id.Value);
        }
        else
        {
            DeviceServiceUri = deviceServiceUri ?? string.Empty;
            Name = suggestedName ?? string.Empty;
        }

        return Page();
    }

    /// <summary>A saved camera's connection: ONVIF, or the RTSP addresses it was added with.</summary>
    private void LoadConnection(Camera camera)
    {
        ConnectionType = camera.IsRtspOnly ? "Rtsp" : "Onvif";
        if (!camera.IsRtspOnly) return;
        MainStreamUri = camera.Streams.FirstOrDefault(s => s.Role == CameraStreamRole.Main)?.RtspUri;
        SubStreamUri = camera.Streams.FirstOrDefault(s => s.Role == CameraStreamRole.Sub)?.RtspUri;
    }

    /// <summary>Test stream: an RTSP DESCRIBE of the addresses typed in, without saving anything.
    /// Answers JSON for the page's script, so the form (and the password typed into it) stays as it
    /// is. Editing a camera, a blank password uses the saved one if the host is unchanged.</summary>
    public async Task<IActionResult> OnPostTestStreamAsync()
    {
        if (string.IsNullOrWhiteSpace(MainStreamUri))
            return new JsonResult(new { ok = false, messages = new[] { Loc.T("server.camera.rtspUrlInvalid") } });
        try
        {
            var results = await cameraService.TestRtspStreamsAsync(MainStreamUri, SubStreamUri, Username, Password, Id);
            var messages = results.Select(r => r.Result.Ok
                ? Loc.T("cameras.edit.testStreamOk", new { stream = r.Role, codec = CodecLabel(r.Result.VideoCodec), audio = AudioLabel(r.Result.AudioCodec) })
                : Loc.T("server.camera.rtspStreamFailed", new { stream = r.Role, error = r.Result.Error })).ToList();
            return new JsonResult(new { ok = results.All(r => r.Result.Ok), messages });
        }
        catch (Exception ex)
        {
            // Always JSON: the button's script reads the answer, so an error page would only show as
            // a parse error.
            return new JsonResult(new { ok = false, messages = new[] { LarisVMS.Web.Helpers.UserFacingError.Message(ex) } });
        }
    }

    private static string CodecLabel(string? codec) => codec switch
    {
        "h264" => "H.264",
        "hevc" => "H.265",
        null => "?",
        _ => codec,
    };

    private static string AudioLabel(string? codec) => codec switch
    {
        null => Loc.T("cameras.edit.testStreamNoAudio"),
        "aac" => Loc.T("cameras.edit.testStreamAudio", new { codec = "AAC" }),
        "pcm_alaw" or "pcm_mulaw" => Loc.T("cameras.edit.testStreamAudio", new { codec = "G.711" }),
        _ => Loc.T("cameras.edit.testStreamAudio", new { codec }),
    };

    /// <summary>Retention + M8 recording-mode fields (Recording.Mode, MotionPreRollSeconds,
    /// MotionPostRollSeconds) — the "own override" + "effective resolved value" pair every
    /// settings-backed field on this page follows, loaded identically in OnGetAsync and
    /// OnPostProbeAsync (both need to show the same picture after their respective actions), so
    /// it's factored here rather than duplicated a third time.</summary>
    private async Task LoadEffectiveSettingsAsync(Guid cameraId, Guid? nodeId)
    {
        var ownRetentionOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Retention.Days");
        RetentionDaysOverride = int.TryParse(ownRetentionOverride, out var days) ? days : null;
        EffectiveRetentionDays = await settings.GetAsync("Retention.Days", 30, cameraId: cameraId, nodeId: nodeId);

        var ownArchiveRetentionOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Archive.RetentionDays");
        ArchiveRetentionDaysOverride = int.TryParse(ownArchiveRetentionOverride, out var ard) ? ard : null;
        EffectiveArchiveEnabled = await settings.GetAsync("Archive.Enabled", false, cameraId: cameraId, nodeId: nodeId);
        EffectiveArchiveRetentionDays = await settings.GetAsync("Archive.RetentionDays", 0, cameraId: cameraId, nodeId: nodeId);

        RecordingModeOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Recording.Mode") ?? "";
        EncryptOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Storage.Encrypt") ?? "";
        EffectiveEncrypt = LarisVMS.Infrastructure.Services.NodeService.NormalizeEncryptMode(
            await settings.GetAsync("Storage.Encrypt", "Off", cameraId: cameraId, nodeId: nodeId));
        EncryptionReady = (await footageKeys.GetStatusAsync()).Ready;
        EffectiveRecordingMode = await settings.GetAsync("Recording.Mode", "Continuous", cameraId: cameraId, nodeId: nodeId);

        var ownPreRollOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Recording.MotionPreRollSeconds");
        MotionPreRollSecondsOverride = int.TryParse(ownPreRollOverride, out var preRoll) ? preRoll : null;
        EffectiveMotionPreRollSeconds = await settings.GetAsync("Recording.MotionPreRollSeconds", 10, cameraId: cameraId, nodeId: nodeId);

        var ownPostRollOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Recording.MotionPostRollSeconds");
        MotionPostRollSecondsOverride = int.TryParse(ownPostRollOverride, out var postRoll) ? postRoll : null;
        EffectiveMotionPostRollSeconds = await settings.GetAsync("Recording.MotionPostRollSeconds", 30, cameraId: cameraId, nodeId: nodeId);

        var ownSegmentSecondsOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Recording.SegmentSeconds");
        SegmentSecondsOverride = int.TryParse(ownSegmentSecondsOverride, out var segmentSeconds) ? segmentSeconds : null;
        EffectiveSegmentSeconds = await settings.GetAsync("Recording.SegmentSeconds", 60, cameraId: cameraId, nodeId: nodeId);

        var ownConfidenceOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.Confidence");
        ConfidenceOverride = double.TryParse(ownConfidenceOverride, out var confidence) ? confidence : null;
        EffectiveConfidence = await settings.GetAsync("Detection.Confidence", 0.35, cameraId: cameraId, nodeId: nodeId);

        var ownIouOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.Iou");
        IouOverride = double.TryParse(ownIouOverride, out var iou) ? iou : null;
        EffectiveIou = await settings.GetAsync("Detection.Iou", 0.5, cameraId: cameraId, nodeId: nodeId);

        AiDetectionStreamRoleOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "AiDetection.StreamRole") ?? "";
        EffectiveAiDetectionStreamRole = await settings.GetAsync("AiDetection.StreamRole", "Sub", cameraId: cameraId, nodeId: nodeId);
        AiDetectionOrientationOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "AiDetection.Orientation") ?? "";
        EffectiveAiDetectionOrientation = await settings.GetAsync("AiDetection.Orientation", "Auto", cameraId: cameraId, nodeId: nodeId);
        TalkMethodOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Talk.Method") ?? "";
        EffectiveTalkMethod = await settings.GetAsync("Talk.Method", "Auto", cameraId: cameraId, nodeId: nodeId);

        RejectMotionJitterOverride =
            await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.RejectMotionJitter") is { } ownJitter
            && bool.TryParse(ownJitter, out var jitterOverride) ? jitterOverride.ToString() : "";
        EffectiveRejectMotionJitter = await settings.GetAsync("Detection.RejectMotionJitter", false, cameraId: cameraId, nodeId: nodeId);
        var ownJitterPixels = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.MotionJitterPixels");
        MotionJitterPixelsOverride = int.TryParse(ownJitterPixels, out var jitterPixels) ? jitterPixels : null;
        EffectiveMotionJitterPixels = await settings.GetAsync("Detection.MotionJitterPixels", 3, cameraId: cameraId, nodeId: nodeId);
        var ownMode = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.MovementMode");
        MovementModeOverride = ownMode is "Standard" or "Legacy" ? ownMode : "";
        EffectiveMovementMode = await settings.GetAsync("Detection.MovementMode", "Standard", cameraId: cameraId, nodeId: nodeId) == "Legacy" ? "Legacy" : "Standard";
        var ownSensitivity = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.MovementSensitivity");
        MovementSensitivityOverride = ownSensitivity is "Low" or "Normal" or "High" ? ownSensitivity : "";
        var sensitivity = await settings.GetAsync("Detection.MovementSensitivity", "Normal", cameraId: cameraId, nodeId: nodeId);
        EffectiveMovementSensitivity = sensitivity is "Low" or "High" ? sensitivity : "Normal";
        IgnoredObjectsOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.IgnoredObjects");
        IgnoredObjectsMode = IgnoredObjectsOverride is null ? "" : "Custom";
        // The inherited value: the node's override if it has one, otherwise the global default.
        var inherited = (nodeId is { } nid ? await settings.GetOwnOverrideAsync(SettingScope.Node, nid, "Detection.IgnoredObjects") : null)
            ?? await settings.GetRawAsync("Detection.IgnoredObjects");
        var inheritedSet = LarisVMS.Core.CocoCategoryMap.ParseIgnoredObjects(inherited);
        EffectiveIgnoredObjects = inheritedSet.Count == 0
            ? Loc.T("cameras.edit.ignoredObjectsNothing")
            : string.Join(", ", inheritedSet.Select(LarisVMS.Core.CocoCategoryMap.LocalizedClassName));

        var ownMaxFps = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, "Detection.MaxFps");
        MaxFpsOverride = int.TryParse(ownMaxFps, out var maxFps) ? maxFps : null;
        EffectiveMaxFps = await settings.GetAsync("Detection.MaxFps", 7, cameraId: cameraId, nodeId: nodeId);

        FaceDetectionOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, LarisVMS.Core.FaceSettings.EnabledKey) is { } ownFaces
            && bool.TryParse(ownFaces, out var facesOn) ? facesOn.ToString() : "";
        EffectiveFaceDetection = await settings.GetAsync(LarisVMS.Core.FaceSettings.EnabledKey, false, cameraId: cameraId, nodeId: nodeId);
        var ownFaceConfidence = await settings.GetOwnOverrideAsync(SettingScope.Camera, cameraId, LarisVMS.Core.FaceSettings.ConfidenceKey);
        FaceConfidenceOverride = double.TryParse(ownFaceConfidence, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var fc) ? fc : null;
        EffectiveFaceConfidence = await settings.GetAsync(LarisVMS.Core.FaceSettings.ConfidenceKey, LarisVMS.Core.FaceSettings.DefaultConfidence, cameraId: cameraId, nodeId: nodeId);

        var zones = await zoneService.ListAsync(cameraId);
        HasServerMotionZone = zones.Any(z => z.Kind == ZoneKind.ServerMotion && z.IsEnabled);

        var eventTagRules = await eventTagRuleService.ListAsync(cameraId);
        HasDrivingEventRule = eventTagRules.Any(r => r.DrivesRecording && r.IsEnabled);

        var scheduleWindows = await scheduleWindowService.ListAsync(cameraId);
        HasScheduleWindow = scheduleWindows.Any(w => w.IsEnabled);
    }

    /// <summary>Named, not the unnamed OnPostAsync: the form has no explicit action, so a handler-less
    /// Save posts to the current document URL — which still reads "?handler=Probe" after Re-probe
    /// (that handler returns Page(), it doesn't redirect). Save would then silently re-probe instead
    /// of writing. Same fix as Admin/Settings/Detection's own Save.</summary>
    public async Task<IActionResult> OnPostSaveAsync()
    {
        Nodes = await nodeService.ListAsync();

        try
        {
            if (Id is null)
            {
                // Stays on Edit (rather than Index) so the auto-probe this triggers — capabilities,
                // streams — is immediately visible; that feedback matters most right when a camera
                // is first added. No initial group here — group membership is set up afterward on
                // Cameras/Groups; every camera picks up the built-in "All Cameras" group regardless
                // (CameraService.AddAsync).
                var camera = await cameraService.AddAsync(IsRtsp
                    ? new AddCameraRequest(Name, string.Empty, Username, Password, GroupId: null,
                        MainStreamUri: MainStreamUri ?? string.Empty, SubStreamUri: SubStreamUri)
                    : new AddCameraRequest(Name, DeviceServiceUri, Username, Password, GroupId: null));
                if (NodeId is not null)
                    await nodeService.AssignCameraAsync(camera.Id, NodeId);
                await LogAsync("Camera.Create", $"{Name} ({camera.Id})");
                return RedirectToPage("Edit", new { id = camera.Id });
            }

            var quotaBytes = QuotaGb is { } gb ? (long)(gb * 1024 * 1024 * 1024) : (long?)null;

            // Read the pre-edit state first so the audit entry can say what actually changed rather
            // than only naming the camera. Credentials are reported via SecretChanged rather than a
            // real before/after comparison: GetAsync deliberately never projects them (see
            // ProjectWithoutCredentials), and a blank submission means "leave unchanged" — so a
            // non-blank submission is the only signal available, and the value itself must never
            // reach the log regardless.
            var before = await cameraService.GetAsync(Id.Value);
            var oldRetentionOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, Id.Value, "Retention.Days");
            var oldArchiveRetentionOverride = await settings.GetOwnOverrideAsync(SettingScope.Camera, Id.Value, "Archive.RetentionDays");

            var motionDetectionSource = Enum.TryParse<MotionDetectionSource>(MotionDetectionSourceOverride, out var mds) ? mds : (MotionDetectionSource?)null;

            var rtspCamera = before?.IsRtspOnly == true;
            // A camera added by RTSP URL has no device service URL; an empty main address would mean
            // "unchanged" to UpdateAsync, so it's refused here instead.
            if (rtspCamera && string.IsNullOrWhiteSpace(MainStreamUri))
                throw new ArgumentException(Loc.T("server.camera.rtspUrlInvalid"));
            await cameraService.UpdateAsync(Id.Value, Name, NodeId, Username, Password, IsEnabled, quotaBytes,
                rtspCamera ? null : DeviceServiceUri, AiDetectionEnabled, motionDetectionSource, ServerMotionEnabled,
                mainStreamUri: rtspCamera ? MainStreamUri : null, subStreamUri: rtspCamera ? SubStreamUri ?? string.Empty : null);

            // Stream addresses as saved, not as typed: one typed with a password in it is stored without.
            var after = rtspCamera ? await cameraService.GetAsync(Id.Value) : null;
            static string? StreamUri(Camera? c, CameraStreamRole role) => c?.Streams.FirstOrDefault(s => s.Role == role)?.RtspUri;

            var details = AuditDiff.Build(
                AuditDiff.Of("Name", before?.Name, Name),
                AuditDiff.Of("Device service URL", rtspCamera ? null : before?.DeviceServiceUri, rtspCamera ? null : DeviceServiceUri),
                AuditDiff.Of("Main stream URL", StreamUri(rtspCamera ? before : null, CameraStreamRole.Main), StreamUri(after, CameraStreamRole.Main)),
                AuditDiff.Of("Sub stream URL", StreamUri(rtspCamera ? before : null, CameraStreamRole.Sub), StreamUri(after, CameraStreamRole.Sub)),
                AuditDiff.Of("Node", NodeName(before?.NodeId), NodeName(NodeId)),
                AuditDiff.Of("Enabled", before?.IsEnabled.ToString(), IsEnabled.ToString()),
                AuditDiff.Of("Quota", QuotaText(before?.QuotaBytes), QuotaText(quotaBytes)),
                AuditDiff.Of("Retention override", oldRetentionOverride, RetentionDaysOverride?.ToString()),
                AuditDiff.Of("Archive retention override", oldArchiveRetentionOverride, ArchiveRetentionDaysOverride?.ToString()),
                AuditDiff.Of("AI detection enabled", before?.AiDetectionEnabled.ToString(), AiDetectionEnabled.ToString()),
                AuditDiff.Of("Motion detection source", before?.MotionDetectionSource?.ToString(), motionDetectionSource?.ToString()),
                AuditDiff.Of("Server-side motion detection enabled", before?.ServerMotionEnabled.ToString(), ServerMotionEnabled.ToString()),
                AuditDiff.SecretChanged("Username", !string.IsNullOrWhiteSpace(Username)),
                AuditDiff.SecretChanged("Password", !string.IsNullOrWhiteSpace(Password)));

            await LogAsync("Camera.Update", details is null ? $"{Name} ({Id})" : $"{Name} ({Id}) — {details}");
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Retention.Days",
                RetentionDaysOverride?.ToString(), User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Archive.RetentionDays",
                ArchiveRetentionDaysOverride?.ToString(), User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Recording.Mode",
                string.IsNullOrEmpty(RecordingModeOverride) ? null : RecordingModeOverride, User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Storage.Encrypt",
                string.IsNullOrEmpty(EncryptOverride) ? null : LarisVMS.Infrastructure.Services.NodeService.NormalizeEncryptMode(EncryptOverride),
                User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Recording.MotionPreRollSeconds",
                MotionPreRollSecondsOverride?.ToString(), User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Recording.MotionPostRollSeconds",
                MotionPostRollSecondsOverride?.ToString(), User.Identity?.Name);
            // Same clamp NodeService.GetConfigAsync applies when resolving this for a node.
            var clampedSegmentSecondsOverride = SegmentSecondsOverride is { } s ? Math.Clamp(s, 5, 300) : (int?)null;
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Recording.SegmentSeconds",
                clampedSegmentSecondsOverride?.ToString(), User.Identity?.Name);

            // Same 0-1 clamp Admin/Settings/Detection applies to the global default.
            var clampedConfidenceOverride = ConfidenceOverride is { } conf ? Math.Clamp(conf, 0, 1) : (double?)null;
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.Confidence",
                clampedConfidenceOverride?.ToString("0.####"), User.Identity?.Name);
            var clampedIouOverride = IouOverride is { } io ? Math.Clamp(io, 0, 1) : (double?)null;
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.Iou",
                clampedIouOverride?.ToString("0.####"), User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "AiDetection.StreamRole",
                string.IsNullOrEmpty(AiDetectionStreamRoleOverride) ? null : AiDetectionStreamRoleOverride, User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "AiDetection.Orientation",
                string.IsNullOrEmpty(AiDetectionOrientationOverride) ? null : AiDetectionOrientationOverride, User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Talk.Method",
                TalkMethodOverride is "Auto" or "Onvif" or "CameraApi" ? TalkMethodOverride : null, User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.RejectMotionJitter",
                string.IsNullOrEmpty(RejectMotionJitterOverride) ? null : RejectMotionJitterOverride, User.Identity?.Name);
            // Same 1-15 clamp NodeService.GetConfigAsync applies when resolving this for a node.
            var clampedJitterPixelsOverride = MotionJitterPixelsOverride is { } jp ? Math.Clamp(jp, 1, 15) : (int?)null;
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.MotionJitterPixels",
                clampedJitterPixelsOverride?.ToString(), User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.MovementMode",
                MovementModeOverride is "Standard" or "Legacy" ? MovementModeOverride : null, User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.MovementSensitivity",
                MovementSensitivityOverride is "Low" or "Normal" or "High" ? MovementSensitivityOverride : null, User.Identity?.Name);
            // "Custom" with nothing ticked is a real choice (detect everything here), so it's stored
            // as IgnoreNothing; an empty override would mean inherit.
            var ignoredObjects = IgnoredObjectsMode == "Custom"
                ? Components.Shared.IgnoredObjectsPicker.FromForm(Request.Form) is { Length: > 0 } chosen ? chosen : LarisVMS.Core.CocoCategoryMap.IgnoreNothing
                : null;
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.IgnoredObjects", ignoredObjects, User.Identity?.Name);
            // Same 0-60 clamp Admin/Settings/Detection applies to the global default; 0 = no cap.
            var clampedMaxFpsOverride = MaxFpsOverride is { } mf ? Math.Clamp(mf, 0, 60) : (int?)null;
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Detection.MaxFps",
                clampedMaxFpsOverride?.ToString(), User.Identity?.Name);
            // Faces: same clamps NodeService.GetConfigAsync applies.
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, LarisVMS.Core.FaceSettings.EnabledKey,
                FaceDetectionOverride is "True" or "False" ? FaceDetectionOverride : null, User.Identity?.Name);
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, LarisVMS.Core.FaceSettings.ConfidenceKey,
                FaceConfidenceOverride is { } fco ? Math.Clamp(fco, 0.05, 0.99).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture) : null,
                User.Identity?.Name);
            // The minimum face size is global only now: clear a per-camera value left from before.
            await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, LarisVMS.Core.FaceSettings.MinRecognitionPxKey,
                null, User.Identity?.Name);
            return Redirect("/Cameras");
        }
        catch (Exception ex)
        {
            ErrorMessage = LarisVMS.Web.Helpers.UserFacingError.Message(ex);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostSplitChannelsAsync()
    {
        if (Id is null) return Redirect("/Cameras");

        try
        {
            var created = await cameraService.SplitChannelsAsync(Id.Value);
            await LogAsync("Camera.SplitChannels", $"{Name} ({Id}) — {created} channel camera(s) added");
            ProbeMessage = created == 0
                ? Loc.T("cameras.edit.noAdditionalChannelsToAdd")
                : Loc.Plural("cameras.edit.addedCamerasPerChannel", created);
        }
        catch (Exception ex)
        {
            ErrorMessage = LarisVMS.Web.Helpers.UserFacingError.Message(ex);
        }
        return RedirectToPage("Edit", new { id = Id });
    }

    /// <summary>Asks this camera's recorder to encrypt the footage it already has (not just new
    /// recordings). The node notices on its next config poll and works through it in the background.</summary>
    public async Task<IActionResult> OnPostEncryptExistingAsync()
    {
        if (Id is null) return Redirect("/Cameras");
        await settings.SetOverrideAsync(SettingScope.Camera, Id.Value, "Storage.EncryptExistingRequestedUtc",
            DateTime.UtcNow.ToString("o", System.Globalization.CultureInfo.InvariantCulture), User.Identity?.Name);
        await auditService.LogAsync("Camera.EncryptExisting", User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
            User.Identity?.Name, HttpContext.Connection.RemoteIpAddress?.ToString(), $"Camera {Id}: encrypt existing footage requested");
        return RedirectToPage(new { id = Id, encrypting = "existing" });
    }

    public async Task<IActionResult> OnPostProbeAsync()
    {
        if (Id is null) return Redirect("/Cameras");

        var summary = await cameraService.ProbeAsync(Id.Value);
        ProbeMessage = summary.Error is null
            ? Loc.Plural("cameras.edit.probedStreamsFound", summary.StreamCount)
            : Loc.T("cameras.edit.probeFailed", new { error = summary.Error });

        // Only meaningful right after a probe, which is the only thing that reports the device's
        // channel list — the page's normal GET has no probe result to read it from.
        DetectedChannelCount = summary.VideoSourceTokens?.Count ?? 0;

        var camera = await cameraService.GetAsync(Id.Value);
        if (camera is not null)
        {
            Name = camera.Name;
            DeviceServiceUri = camera.DeviceServiceUri;
            CurrentGroups = camera.Groups.Where(g => g.Id != CameraGroup.AllCamerasId).OrderBy(g => g.Name).ToList();
            NodeId = camera.NodeId;
            IsEnabled = camera.IsEnabled;
            Capabilities = camera.Capabilities;
            Streams = camera.Streams.ToList();
            LoadConnection(camera);
            QuotaGb = camera.QuotaBytes is { } q ? Math.Round(q / 1024m / 1024 / 1024, 2) : null;
            VideoSourceToken = camera.VideoSourceToken;
            IntegrationKey = camera.IntegrationKey;
            AiDetectionEnabled = camera.AiDetectionEnabled;
            MotionDetectionSourceOverride = camera.MotionDetectionSource?.ToString() ?? "";
            ServerMotionEnabled = camera.ServerMotionEnabled;

            await LoadEffectiveSettingsAsync(Id.Value, camera.NodeId);
            StorageUsedBytes = (await cameraService.GetStorageUsageAsync()).GetValueOrDefault(Id.Value);
        }
        Nodes = await nodeService.ListAsync();
        return Page();
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (Id is not null)
        {
            var camera = await cameraService.GetAsync(Id.Value);
            try
            {
                await cameraService.DeleteAsync(Id.Value);
            }
            catch (InvalidOperationException ex)
            {
                // Refused — e.g. footage under an evidence lock. Re-render the page with the reason.
                await OnGetAsync(Id, null, null);
                ErrorMessage = ex.Message;
                return Page();
            }
            await LogAsync("Camera.Delete", $"{camera?.Name ?? "?"} ({Id})");
        }
        return Redirect("/Cameras");
    }

    private Task LogAsync(string action, string details) =>
        auditService.LogAsync(action, User.Identity is { IsAuthenticated: true }
            ? User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value : null,
            User.Identity?.Name, HttpContext.Connection.RemoteIpAddress?.ToString(), details);

    // A name rather than a raw GUID in the audit trail — "Node: NVR1 → WINSERV1" is readable months
    // later in a way two opaque ids never are. Already loaded by OnPostAsync, so this costs no extra
    // query. Falls back to the id if the referenced row is gone (deleted between the edit being loaded
    // and submitted), which is still better than logging nothing.
    private string NodeName(Guid? nodeId) => nodeId is null
        ? string.Empty
        : Nodes.FirstOrDefault(n => n.Id == nodeId)?.Name ?? nodeId.ToString()!;

    private static string QuotaText(long? quotaBytes) => quotaBytes is { } bytes
        ? $"{Math.Round(bytes / 1024m / 1024 / 1024, 2)} GB"
        : string.Empty;

    public async Task<IActionResult> OnPostUpdateStreamAsync(Guid streamId, bool streamIsEnabled, string? customName)
    {
        if (Id is not { } cameraId || !await cameraService.UpdateStreamAsync(cameraId, streamId, streamIsEnabled, customName))
            return NotFound();
        return RedirectToPage("Edit", new { id = Id });
    }
}
