using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using vatsys;

namespace OzServerPlugin;

// Checks the TAS each tracked flight is flying against its flight plan, as the OzTAS plugin did,
// and reports it to OzServer for the website's /console (TAS). A flight whose filed TAS looks wrong has
// TAS shown in its label, where RAM goes (TasAlerts).
//
// vatSys estimates each waypoint from the flight plan's TAS. When the aircraft passes a waypoint, the
// time it did (its ATO) is compared with the estimate vatSys made for it when the previous one was
// passed. More than two minutes out at two waypoints, and the TAS is worth checking (TasLeg.OutBy).
// The time the aircraft would get to the next waypoint at its groundspeed is sent for the console to
// show, and decides nothing.
//
// A leg only counts if, all the way along it, the aircraft:
//   - stayed within LevelBand of its RFL (cruising, not climbing or descending to it);
//   - was not vectored: no heading in its label (LabelOpData "H270", "HDG 270") ...
//   - ... and not more than OffRouteNm off the leg it was meant to be flying;
//   - was not given a direct, or any other change to the leg;
//   - was not holding.
// A leg that breaks any of them is not counted when its waypoint is passed, late or not.
//
// Only flights this controller tracks, so each flight is reported by one client: the one
// tracking it.
public sealed class TasMonitor
{
    static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(15);
    const int LevelBand = 4000;
    const double OffRouteNm = 5;

    // A heading in the label: H270, HDG 270, LH090, RH 180.
    static readonly Regex HeadingInLabel = new(@"(?<![A-Z])(?:HDG|LH|RH|H)\s?[0-3]\d{2}(?!\d)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    readonly OzServerApiClient _api = new();
    readonly Dictionary<string, TasLeg> _legs = new(StringComparer.OrdinalIgnoreCase);
    readonly TasAlerts _alerts = new();
    readonly Timer _timer;
    int _running;

    public TasMonitor()
    {
        _alerts.Start();
        Network.Disconnected += (_, _) =>
        {
            lock (_legs)
                _legs.Clear();
            _alerts.Clear();
        };
        OzServerMode.DisabledChanged += (_, _) => _alerts.Clear();
        _timer = new Timer(_ => _ = CheckAsync(), null, CheckInterval, CheckInterval);
    }

    async Task CheckAsync()
    {
        if (OzServerMode.FlightFeaturesOff || !Network.IsConnected || NetworkServer.Current == null || NetworkIdentity.Current == null)
        {
            _alerts.Clear();
            return;
        }
        if (Interlocked.Exchange(ref _running, 1) == 1)
            return;
        try
        {
            var checks = new Dictionary<string, TasAlerts.Check>(StringComparer.OrdinalIgnoreCase);
            var flights = Check(checks);
            // Before the report, and whether or not OzServer answers it.
            _alerts.Update(checks);
            var result = await _api.ReportTasAsync(flights).ConfigureAwait(false);
            TakeOver(result.Legs);
        }
        catch (Exception ex)
        {
            ActionLog.Log("Tas", $"Couldn't report the TAS checks: {ex.Message}");
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    // Legs OzServer carried over for flights picked up part way along one - after a reconnect, a
    // vatSys restart or a handoff - from whoever reported them before. Timed from here as though
    // this client had seen the previous waypoint passed itself. ML-ELW_CTR restarted vatSys between
    // DOSEL and ARRAN (14 Dec 2026), and VOZ867's ARRAN went untimed.
    void TakeOver(IEnumerable<OzServerTasCarriedLegDto> carried)
    {
        lock (_legs)
        {
            foreach (var c in carried)
            {
                if (_legs.TryGetValue(c.Callsign, out var leg)
                    && string.Equals(leg.Next, c.Waypoint, StringComparison.OrdinalIgnoreCase))
                    leg.TakeOver(c.Eto.ToUniversalTime(), c.LegStart?.ToUniversalTime(), c.LegTas, c.LegSpoiled, Result(c.Last), Result(c.Previous));
            }
        }
    }

    static TasLeg.Result? Result(OzServerTasResultDto? dto) => dto == null ? null : new TasLeg.Result
    {
        Waypoint = dto.Waypoint, Eto = dto.Eto.ToUniversalTime(), Ato = dto.Ato.ToUniversalTime(),
        Start = dto.Start?.ToUniversalTime(), Tas = dto.Tas
    };

    static OzServerTasResultDto? Dto(TasLeg.Result? result) => result == null ? null : new OzServerTasResultDto
    {
        Waypoint = result.Waypoint, Eto = result.Eto, Ato = result.Ato, DeltaSeconds = result.DeltaSeconds,
        Start = result.Start, Tas = result.Tas
    };

    List<OzServerTasFlightDto> Check(Dictionary<string, TasAlerts.Check> checks)
    {
        var now = DateTime.UtcNow;
        var flights = new List<OzServerTasFlightDto>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var fdr in FDP2.GetFDRs.ToList())
        {
            if (string.IsNullOrEmpty(fdr.Callsign) || !fdr.IsTrackedByMe)
                continue;
            try
            {
                if (CheckOne(fdr, now, checks) is { } flight)
                {
                    flights.Add(flight);
                    seen.Add(fdr.Callsign);
                }
            }
            catch (Exception)
            {
                // The route was being re-parsed on vatSys's thread: the next check has it.
            }
        }

        lock (_legs)
        {
            foreach (var gone in _legs.Keys.Where(callsign => !seen.Contains(callsign)).ToList())
                _legs.Remove(gone);
        }
        return flights;
    }

    OzServerTasFlightDto? CheckOne(FDP2.FDR fdr, DateTime now, Dictionary<string, TasAlerts.Check> checks)
    {
        if (SectorLocator.LiveTrack(fdr) is not { LatLong: { } position } track)
            return null;
        var route = fdr.ParsedRoute.ToList();
        var indexes = Waypoints(route);
        var waypoints = indexes.Select(i => new TasLeg.Waypoint
        {
            Name = route[i].Intersection.Name ?? "",
            Ato = Time(route[i].ATO),
            // An estimate a controller entered (IsPETO) leaves vatSys's own, TAS-based one in SETO.
            Eto = Time(route[i].IsPETO ? route[i].SETO : route[i].ETO)
        }).ToList();
        var (passed, next) = TasLeg.Position(waypoints);
        if (next < 0)
            return null;

        TasLeg leg;
        lock (_legs)
        {
            if (!_legs.TryGetValue(fdr.Callsign, out leg!))
                _legs[fdr.Callsign] = leg = new TasLeg();
        }

        int? tas = fdr.TAS > 0 ? fdr.TAS : null;
        leg.Check(waypoints, tas, now);

        // What breaks the leg, checked every time.
        var altitude = track.CorrectedAltitude;
        var from = passed >= 0 ? route[indexes[passed]].Intersection.LatLong : null;
        var to = route[indexes[next]].Intersection.LatLong;
        var fromIndex = passed >= 0 ? indexes[passed] : 0;
        string? breaks = null;
        if (fdr.RFL > 0 && altitude != -1 && Math.Abs(altitude - fdr.RFL) > LevelBand)
            breaks = "level";
        else if (!string.IsNullOrEmpty(fdr.LabelOpData) && HeadingInLabel.IsMatch(fdr.LabelOpData))
            breaks = "vectored";
        else if (from != null && OffLegNm(from, to, position) > OffRouteNm)
            breaks = "off_route";
        // Late by the hold, which says nothing of the TAS.
        else if (FdrSync.Holds(route).Keys.Any(fix => fix >= fromIndex && fix <= indexes[next]))
            breaks = "holding";
        leg.Break(breaks);

        // Where the aircraft will be at its groundspeed, against the estimate. For the console to show.
        DateTime? projected = null;
        if (leg.Eto != null && track.GroundSpeed > 50)
            projected = now + TimeSpan.FromHours(DistanceNm(position, to) / track.GroundSpeed);

        checks[fdr.Callsign] = new TasAlerts.Check { OutBy = leg.OutBy(tas), Tas = tas, Leg = leg };

        return new OzServerTasFlightDto
        {
            Callsign = fdr.Callsign,
            Waypoint = leg.Next,
            Eto = leg.Eto,
            LegStart = leg.Eto != null ? leg.Start : null,
            LegTas = leg.Eto != null ? leg.Tas : null,
            Projected = projected,
            ProjectedDeltaSeconds = projected is { } p && leg.Eto is { } e ? (int)Math.Round((p - e).TotalSeconds) : null,
            Last = Dto(leg.Last),
            Previous = Dto(leg.Previous),
            // Whether this leg still counts, and why not if it does not.
            Status = breaks ?? leg.Spoiled ?? (leg.Eto == null ? "waiting" : "monitoring"),
            LegSpoiled = leg.Spoiled,
            Altitude = altitude != -1 ? altitude : null,
            Rfl = fdr.RFL > 0 ? fdr.RFL : null,
            Tas = tas,
            GroundSpeed = track.GroundSpeed > 0 ? (int)Math.Round(track.GroundSpeed) : null
        };
    }

    // The indexes of the route's real waypoints: not the points vatSys adds where the aircraft is
    // (APRUPR), sector crossings or trials.
    internal static List<int> Waypoints(List<FDP2.FDR.ExtractedRoute.Segment> route) =>
        Enumerable.Range(0, route.Count)
            .Where(i => route[i]?.Intersection?.LatLong != null && route[i].Type == FDP2.FDR.ExtractedRoute.Segment.SegmentTypes.WAYPOINT)
            .ToList();

    // How far, in nautical miles, a position is off the great circle from one point to another, or
    // from the nearer end when it is not between them.
    internal static double OffLegNm(Coordinate from, Coordinate to, Coordinate position)
    {
        const double radius = 3440.065;
        double length = DistanceNm(from, to) / radius, gone = DistanceNm(from, position) / radius;
        if (length == 0 || gone == 0)
            return gone * radius;
        var angle = Bearing(from, position) - Bearing(from, to);
        if (Math.Cos(angle) < 0)
            return gone * radius;
        var across = Math.Asin(Math.Max(-1, Math.Min(1, Math.Sin(gone) * Math.Sin(angle))));
        var along = Math.Acos(Math.Max(-1, Math.Min(1, Math.Cos(gone) / Math.Cos(across))));
        return along > length ? DistanceNm(to, position) : Math.Abs(across) * radius;
    }

    static double Bearing(Coordinate a, Coordinate b)
    {
        double lat1 = a.Latitude * Math.PI / 180, lat2 = b.Latitude * Math.PI / 180, dLon = (b.Longitude - a.Longitude) * Math.PI / 180;
        return Math.Atan2(Math.Sin(dLon) * Math.Cos(lat2), Math.Cos(lat1) * Math.Sin(lat2) - Math.Sin(lat1) * Math.Cos(lat2) * Math.Cos(dLon));
    }

    static double DistanceNm(Coordinate a, Coordinate b)
    {
        double ToRad(double d) => d * Math.PI / 180;
        var dLat = ToRad(b.Latitude - a.Latitude);
        var dLon = ToRad(b.Longitude - a.Longitude);
        var h = Math.Sin(dLat / 2) * Math.Sin(dLat / 2)
                + Math.Cos(ToRad(a.Latitude)) * Math.Cos(ToRad(b.Latitude)) * Math.Sin(dLon / 2) * Math.Sin(dLon / 2);
        return 2 * 3440.065 * Math.Asin(Math.Min(1, Math.Sqrt(h)));
    }

    static DateTime? Time(DateTime value) => FdrSync.RouteTime(value);
}
