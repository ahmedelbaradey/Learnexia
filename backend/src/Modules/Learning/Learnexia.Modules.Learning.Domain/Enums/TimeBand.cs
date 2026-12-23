namespace Learnexia.Modules.Learning.Domain.Enums;

/// <summary>
/// Fixed local-time bands (P3-13a): Morning 05-11, Afternoon 12-16, Evening 17-20, Night 21-04.
/// Declaration order is the deterministic tie-break order.
/// </summary>
public enum TimeBand
{
    Morning = 0,
    Afternoon = 1,
    Evening = 2,
    Night = 3,
}
