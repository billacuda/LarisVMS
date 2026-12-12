namespace LarisVMS.Core.Entities;

/// <summary>A person merged into another: anything still holding the old id (an alert rule saved
/// in another tab, a node that hasn't fetched the new gallery, a bookmarked link) is pointed at the
/// person it became.</summary>
public class PersonMergeRedirect
{
    public Guid OldPersonId { get; set; }
    public Guid NewPersonId { get; set; }
    public DateTime MergedAt { get; set; } = DateTime.UtcNow;
}
