namespace Learnexia.Modules.Learning.Domain.Enums;

/// <summary>
/// Direction of a per-skill accuracy trend (P3-13a). Raw accuracy slope: because adaptive difficulty
/// keeps accuracy in a band, <see cref="Steady"/> must NOT be read as "not learning".
/// </summary>
public enum TrajectoryDirection
{
    Steady = 0,
    Improving = 1,
    Declining = 2,
}
