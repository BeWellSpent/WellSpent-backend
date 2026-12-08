namespace WellSpent.Application.Plaid.Inactivity;

public enum InactivityStep { None, Reset, Notice1, Notice2, Notice3, Disconnect }

/// <summary>
/// What a connection needs today, from its owner's last activity (#141): a notice at 30, 45 and 55 days, a disconnect
/// at 60. Each step needs the one before it and a gap after it, so an owner already long gone still gets every notice
/// and at least <see cref="MinGapDays"/> days between them before anything is disconnected.
/// </summary>
public static class InactivityRules
{
    public const int Notice1Days = 30, Notice2Days = 45, Notice3Days = 55, DisconnectDays = 60, MinGapDays = 5;

    public static InactivityStep Next(DateTimeOffset? lastActiveAt, int stage, DateTimeOffset? noticeAt, DateTimeOffset now)
    {
        if (lastActiveAt is not { } active) return InactivityStep.None; // unknown activity never acts
        if (stage > 0 && noticeAt is { } sent && active > sent) return InactivityStep.Reset; // back since the last notice

        var idle = (now - active).TotalDays;
        var gapDone = noticeAt is not { } last || (now - last).TotalDays >= MinGapDays;
        return stage switch
        {
            0 when idle >= Notice1Days => InactivityStep.Notice1,
            1 when idle >= Notice2Days && gapDone => InactivityStep.Notice2,
            2 when idle >= Notice3Days && gapDone => InactivityStep.Notice3,
            3 when idle >= DisconnectDays && gapDone => InactivityStep.Disconnect,
            _ when stage > 0 && idle < Notice1Days => InactivityStep.Reset,
            _ => InactivityStep.None,
        };
    }
}
