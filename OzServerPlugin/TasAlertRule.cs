using System;

namespace OzServerPlugin;

// When a flight's label shows TAS: it is more than two minutes out from its estimate, early or late,
// either now (its groundspeed against the ETO of the next waypoint) or as it passed the last one (ATO
// against ETO). Free of vatSys, so it can be tested apart from it. One of these per flight.
sealed class TasAlertRule
{
    public const int LimitSeconds = 120;

    // A flight close to the limit would otherwise go on and off with every wobble of its groundspeed.
    const int ClearSeconds = 105;
    const int ChecksToRaise = 2;

    // One check of a flight - see TasMonitor. The deltas are in seconds, late positive.
    public struct Check
    {
        // Null when this leg does not count, or has no estimate.
        public int? Projected;
        // At the last waypoint passed, if the leg to it counted. Null once another has been passed.
        public int? AtLastWaypoint;
        // The filed TAS now, and what each delta was timed at.
        public int? Tas;
        public int? ProjectedTas;
        public int? LastTas;
    }

    int _over;

    // The delta the label is showing TAS for, or null.
    public int? Showing { get; private set; }

    public int? Next(Check check)
    {
        // The TAS has been put right since: the estimate it was judged against is no longer vatSys's.
        var projected = check.ProjectedTas == check.Tas ? check.Projected : null;
        var last = check.LastTas == check.Tas ? check.AtLastWaypoint : null;

        _over = projected is { } p && Math.Abs(p) > LimitSeconds ? _over + 1 : 0;

        if (projected is { } now && (_over >= ChecksToRaise || (Showing != null && Math.Abs(now) > ClearSeconds)))
            Showing = now;
        // A time already flown is a fact: shown at once, until the next waypoint.
        else if (last is { } ato && Math.Abs(ato) > LimitSeconds)
            Showing = ato;
        else
            Showing = null;
        return Showing;
    }
}
