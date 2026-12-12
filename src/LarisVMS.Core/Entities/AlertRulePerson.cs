namespace LarisVMS.Core.Entities;

/// <summary>A person a "known person" alert rule fires for. A rule with none fires for any named
/// person.</summary>
public class AlertRulePerson
{
    public Guid AlertRuleId { get; set; }
    public AlertRule AlertRule { get; set; } = null!;
    public Guid PersonId { get; set; }
    public Person Person { get; set; } = null!;
}
