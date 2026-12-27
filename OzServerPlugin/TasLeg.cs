using System;
using System.Collections.Generic;
using System.Linq;

namespace OzServerPlugin;

// Times one flight from waypoint to waypoint: vatSys's estimate (ETO) for the next waypoint, as it
// stood when the last one was passed, against when the flight got there (ATO). Free of vatSys, so it
// can be tested on a route apart from it. See TasMonitor.
sealed class TasLeg
{
    // Out by more than this at a waypoint, early or late.
    public const int LimitSeconds = 120;

    // A waypoint of the route. Only real ones: while a flight is on radar vatSys also adds a point
    // where it is, every two minutes or so ("APR"), and works the estimates ahead out again from
    // there. Taken for waypoints, those restarted the leg each time, so nothing was ever timed over
    // more than two minutes (0.5.1 and before).
    public struct Waypoint
    {
        public string Name;
        // Null until it is passed.
        public DateTime? Ato;
        // vatSys's own estimate, from the filed TAS.
        public DateTime? Eto;
    }

    public sealed class Result
    {
        public string Waypoint = "";
        public DateTime Eto;
        public DateTime Ato;
        public DateTime? Start;
        public int? Tas;
        public int DeltaSeconds => (int)Math.Round((Ato - Eto).TotalSeconds);
    }

    bool _seen;
    // The last waypoint passed, and the names on the route, at the last check.
    string? _passed;
    HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);

    // The waypoint being flown to, and the estimate for it when the last one was passed. No estimate
    // for a flight first seen part way along a leg: the one there is then is no longer from the last
    // waypoint.
    public string? Next { get; private set; }
    public DateTime? Eto { get; private set; }
    // When the last waypoint was passed, and the TAS filed then.
    public DateTime? Start { get; private set; }
    public int? Tas { get; private set; }
    // Why this leg will not count, once anything has broken it: until the next waypoint.
    public string? Spoiled { get; private set; }

    // The last two waypoints passed on legs that counted.
    public Result? Last { get; private set; }
    public Result? Previous { get; private set; }

    // The indexes of the last waypoint passed and the next one, -1 for neither. By ATO alone: vatSys
    // also takes a waypoint for passed once its estimate has gone by, which is just what happens to
    // a flight running late.
    public static (int Passed, int Next) Position(IReadOnlyList<Waypoint> route)
    {
        var passed = -1;
        for (var i = 0; i < route.Count; i++)
            if (route[i].Ato != null)
                passed = i;
        return (passed, passed + 1 < route.Count ? passed + 1 : -1);
    }

    public void Check(IReadOnlyList<Waypoint> route, int? tas, DateTime now)
    {
        var (at, next) = Position(route);
        var passed = at >= 0 ? route[at].Name : null;
        var target = next >= 0 ? route[next].Name : null;

        if (!_seen || !Same(passed, _passed) || !Same(target, Next))
        {
            var arrived = Next == null ? null : route.Take(at + 1).Where(w => Same(w.Name, Next) && !(w.Ato < Start)).Select(w => w.Ato).LastOrDefault();
            if (_seen && arrived is { } ato && Eto is { } eto && Spoiled == null)
            {
                Previous = Last;
                Last = new Result { Waypoint = Next!, Eto = eto, Ato = ato, Start = Start, Tas = Tas };
            }

            // The route was changed: the flight did not get to where it was going, or it has passed a
            // point that was not on the route - a direct starts from one vatSys makes where the
            // aircraft is. Neither leg says anything about the TAS.
            var direct = _seen && (Next == null || arrived == null || (passed != null && !_names.Contains(passed)));

            Eto = _seen && next >= 0 ? route[next].Eto : null;
            Start = _seen && at >= 0 ? route[at].Ato ?? now : null;
            Tas = tas;
            Spoiled = direct ? "direct" : null;
            Next = target;
            _passed = passed;
            _seen = true;
        }

        _names = new HashSet<string>(route.Select(w => w.Name), StringComparer.OrdinalIgnoreCase);
    }

    public void Break(string? reason) => Spoiled ??= reason;

    // The leg as whoever tracked the flight before was timing it, kept by OzServer.
    public void TakeOver(DateTime eto, DateTime? start, int? tas, string? spoiled, Result? last, Result? previous)
    {
        if (Eto != null)
            return;
        Eto = eto;
        Start = start;
        Tas = tas ?? Tas;
        Spoiled ??= spoiled;
        if (Last != null)
            return;
        Last = last;
        Previous = previous;
    }

    // How far out the flight was at the last waypoint, if its filed TAS looks wrong: over the limit
    // there and at the one before it, both late or both early, and not filed again since. Null
    // otherwise. One waypoint alone is not enough, and nor is a projection of where it is heading:
    // a slow climb or a reconnect puts either minutes out. The API has the same rule, for the
    // console (routes/tas.ts).
    public int? OutBy(int? tas) =>
        Last is { } last && Previous is { } previous
        && Math.Abs(last.DeltaSeconds) > LimitSeconds && Math.Abs(previous.DeltaSeconds) > LimitSeconds
        && last.DeltaSeconds > 0 == previous.DeltaSeconds > 0
        && last.Tas == tas && previous.Tas == tas
            ? last.DeltaSeconds
            : null;

    static bool Same(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
}
