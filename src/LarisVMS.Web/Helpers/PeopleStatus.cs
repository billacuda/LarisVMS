using LarisVMS.Core.Localization;

namespace LarisVMS.Web.Helpers;

/// <summary>The banner the People pages show after one of their actions redirects back with ?status=.</summary>
public static class PeopleStatus
{
    public static (string? Text, bool IsError) Describe(string? status, string? error, int count = 0) => status switch
    {
        "unclear-removed" => (Loc.T("people.status.unclearRemoved", new { count }), false),
        null or "" => (null, false),
        "merged" => (Loc.T("people.status.merged"), false),
        "moved" => (Loc.T("people.status.moved"), false),
        "rejected" => (Loc.T("people.status.rejected"), false),
        "deleted" => (Loc.T("people.status.deleted"), false),
        "enrolled" => (Loc.T("people.status.enrolled"), false),
        "cover-set" => (Loc.T("people.status.coverSet"), false),
        "merge-none" => (Loc.T("people.status.mergeNone"), true),
        "select-faces" => (Loc.T("people.status.selectFaces"), true),
        "name-taken" => (Loc.T("people.status.nameTaken", new { name = error ?? "" }), true),
        "enroll-empty" => (Loc.T("people.status.enrollEmpty"), true),
        "enroll-too-large" => (Loc.T("people.status.enrollTooLarge"), true),
        "enroll-no-face" => (Loc.T("people.status.enrollNoFace"), true),
        "enroll-no-node" => (string.IsNullOrWhiteSpace(error)
            ? Loc.T("people.status.enrollNoNode")
            : Loc.T("people.status.enrollFailed", new { error }), true),
        _ => (null, false),
    };
}
