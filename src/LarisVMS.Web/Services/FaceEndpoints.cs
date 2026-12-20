using Microsoft.AspNetCore.Mvc;
using LarisVMS.Core.Dtos;
using LarisVMS.Core.Enums;
using LarisVMS.Core.Interfaces;

namespace LarisVMS.Web.Services;

/// <summary>
/// Faces: pictures (a face's thumbnail, a person's cover) for anyone with Faces.View and playback
/// access to the camera the face came from, and the People pages' actions (rename, hide, merge,
/// move, reject, delete, enroll) for Faces.Edit. The actions are plain form posts with an antiforgery
/// token, each returning to the page it came from.
/// </summary>
public static class FaceEndpoints
{
    public static void MapFaceEndpoints(this WebApplication app)
    {
        app.MapGet("/faces/{faceId:long}/thumbnail", async (long faceId, HttpContext ctx, IFaceService faces,
            ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            if (await faces.GetFaceThumbnailAsync(faceId, ct) is not { } thumb) return Results.NotFound();
            var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
            if (accessible is not null && !accessible.Contains(thumb.CameraId)) return Results.Forbid();
            ctx.Response.Headers.CacheControl = "private, max-age=3600";
            return Results.File(thumb.Image, "image/webp");
        }).RequireAuthorization("Faces.View");

        app.MapGet("/people/{personId:guid}/cover", async (Guid personId, HttpContext ctx, IFaceService faces,
            ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            var accessible = await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct);
            var image = await faces.GetPersonCoverAsync(personId, accessible, ct);
            if (image is null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=300";
            return Results.File(image, "image/webp");
        }).RequireAuthorization("Faces.View");

        app.MapPost("/people/{personId:guid}/rename", async (Guid personId, [FromForm] string? name, [FromForm] string? returnUrl,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            try
            {
                await faces.RenameAsync(personId, name, await ActorAsync(ctx, cameraAccess, ct), ct);
            }
            catch (PersonNameTakenException ex)
            {
                return Back(returnUrl, $"/People/{personId}", "name-taken", ex.Name);
            }
            return Back(returnUrl, $"/People/{personId}");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        app.MapPost("/people/{personId:guid}/hide", async (Guid personId, [FromForm] bool hidden, [FromForm] string? returnUrl,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            await faces.SetHiddenAsync(personId, hidden, await ActorAsync(ctx, cameraAccess, ct), ct);
            return Back(returnUrl, $"/People/{personId}");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        app.MapPost("/people/{personId:guid}/cover", async (Guid personId, [FromForm] long faceId, [FromForm] string? returnUrl,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            await faces.SetCoverAsync(personId, faceId, await ActorAsync(ctx, cameraAccess, ct), ct);
            return Back(returnUrl, $"/People/{personId}", "cover-set");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        app.MapPost("/people/{personId:guid}/delete", async (Guid personId, HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            await faces.DeleteAsync(personId, await ActorAsync(ctx, cameraAccess, ct), ct);
            return Results.LocalRedirect("/People?status=deleted");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        app.MapPost("/people/merge", async ([FromForm] Guid keepId, [FromForm] Guid[]? mergeIds, [FromForm] string? returnUrl,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            var others = (mergeIds ?? []).Where(id => id != keepId).ToList();
            if (others.Count == 0) return Back(returnUrl, "/People", "merge-none");
            await faces.MergeAsync(keepId, others, await ActorAsync(ctx, cameraAccess, ct), ct);
            return Results.LocalRedirect($"/People/{keepId}?status=merged");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        // targetPersonId comes in as text: "(a new person)" posts an empty value, and a [FromForm] Guid?
        // turns an empty value into a bare 400 instead of null.
        app.MapPost("/people/faces/move", async ([FromForm] long[]? faceIds, [FromForm] string? targetPersonId, [FromForm] string? returnUrl,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            if (faceIds is not { Length: > 0 }) return Back(returnUrl, "/People", "select-faces");
            Guid? targetId = Guid.TryParse(targetPersonId, out var parsed) ? parsed : null;
            var target = await faces.MoveFacesAsync(faceIds, targetId, await ActorAsync(ctx, cameraAccess, ct), ct);
            return Results.LocalRedirect($"/People/{target}?status=moved");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        app.MapPost("/people/faces/reject", async ([FromForm] long[]? faceIds, [FromForm] string? returnUrl,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            if (faceIds is not { Length: > 0 }) return Back(returnUrl, "/People", "select-faces");
            await faces.RejectFacesAsync(faceIds, await ActorAsync(ctx, cameraAccess, ct), ct);
            return Back(returnUrl, "/People", "rejected");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        app.MapPost("/people/faces/remove-unclear", async (HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, CancellationToken ct) =>
        {
            var removed = await faces.RemoveUnclearFacesAsync(await ActorAsync(ctx, cameraAccess, ct), ct);
            return Results.LocalRedirect($"/People?status=unclear-removed&count={removed}");
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);

        // Enroll: a photo of someone, before they ever walk past a camera. The picture goes to one of
        // the nodes (face models only run there) and only the faces' embeddings and thumbnails come back.
        app.MapPost("/people/enroll", async (IFormFile? file, [FromForm] string? name, [FromForm] Guid? personId,
            HttpContext ctx, IFaceService faces, ICameraAccessService cameraAccess, INodeService nodes, NodeControlClient nodeControl, CancellationToken ct) =>
        {
            var back = personId is { } pid ? $"/People/{pid}" : "/People";
            if (file is null || file.Length == 0) return Back(back, back, "enroll-empty");
            if (file.Length > 20 * 1024 * 1024) return Back(back, back, "enroll-too-large");
            byte[] image;
            using (var ms = new MemoryStream())
            {
                await file.CopyToAsync(ms, ct);
                image = ms.ToArray();
            }

            string? error = null;
            foreach (var node in (await nodes.ListAsync(ct)).OrderByDescending(n => n.LastSeenAt))
            {
                var (result, nodeError) = await nodeControl.EnrollPhotoAsync(node, image, ct);
                if (result is null) { error ??= nodeError; continue; }
                if (result.Faces.Count == 0) return Back(back, back, "enroll-no-face");
                // The clearest face in the photo is the person; a group photo is for the People page to split.
                var best = result.Faces.OrderByDescending(f => f.W * f.H * f.Score).First();
                try
                {
                    var id = await faces.EnrollAsync(personId, name, [best], await ActorAsync(ctx, cameraAccess, ct), ct);
                    return Results.LocalRedirect($"/People/{id}?status=enrolled");
                }
                catch (PersonNameTakenException ex)
                {
                    return Back(back, back, "name-taken", ex.Name);
                }
            }
            return Back(back, back, "enroll-no-node", error);
        }).RequireAuthorization("Faces.Edit").AddEndpointFilter(RefuseOutOfScope);
    }

    private static string UserName(HttpContext ctx) => ctx.User.Identity?.Name ?? "unknown";

    /// <summary>The signed-in editor, for the audit log, and the cameras they may act on: a person or
    /// face seen on any other camera is refused (FaceService throws UnauthorizedAccessException,
    /// answered with 403 by the filter on every People action).</summary>
    private static async Task<FaceActor> ActorAsync(HttpContext ctx, ICameraAccessService cameraAccess, CancellationToken ct) =>
        new(UserName(ctx), ctx.User.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value,
            ctx.Connection.RemoteIpAddress?.ToString(),
            await cameraAccess.GetAccessibleCameraIdsAsync(ctx.User, CameraAccessActions.Playback, ct));

    /// <summary>A change refused because it reaches cameras the editor can't review: 403.</summary>
    private static async ValueTask<object?> RefuseOutOfScope(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try { return await next(context); }
        catch (UnauthorizedAccessException) { return Results.Forbid(); }
    }

    /// <summary>Back to the page the form was on (local addresses only), with a status for its banner.</summary>
    private static IResult Back(string? returnUrl, string fallback, string? status = null, string? error = null)
    {
        var target = !string.IsNullOrEmpty(returnUrl) && returnUrl.StartsWith('/') && !returnUrl.StartsWith("//") && !returnUrl.StartsWith("/\\")
            ? returnUrl : fallback;
        if (status is not null)
        {
            target += (target.Contains('?') ? "&" : "?") + "status=" + Uri.EscapeDataString(status);
            if (!string.IsNullOrEmpty(error)) target += "&error=" + Uri.EscapeDataString(error);
        }
        return Results.LocalRedirect(target);
    }
}
