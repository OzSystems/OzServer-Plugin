using System;
using System.Collections.Generic;
using System.Linq;
using vatsys;

namespace OzServerPlugin;

// Handoffs addressed to a sector rather than a controller (SectorHandoffWindow).
//
// vatSys hands an aircraft to a controller: its handoff menu lists the positions online, and a
// handoff goes to the sector a controller is logged on as. So an aircraft heading into Moree (MNN)
// while Armidale (BN-ARL_CTR) is extending over it has to be handed to ARL - the controller has to
// know who is covering MNN right now. Here the controller names MNN, and the plugin works out who
// that is:
//
//   1. OzServer's record: whoever holds MNN on OzServer (OzServerOwnershipTracker.ControlledByOthers),
//      which covers extensions, relief cover and controllers without the plugin (External). A
//      sector held for a controller whose connection has dropped has nobody to hand to.
//   2. Otherwise vatSys's own picture: a controller online whose position covers MNN as it stands
//      this session (PrimaryPosition.StaffedByOthers) - someone logged on as MNN itself, or a
//      primary whose group takes it in.
//   3. Otherwise nobody covers it, and there is nothing to hand to.
//
// Sectors is what the window lists: every sector vatSys's own lists. One in the same hands as the
// primary above it is worked under that primary, and reads as offline: WOL shows as online while GUN
// has it and BLA has SNO, but not while BLA has both.
//
// The handoff itself is vatSys's own (MMI.HandoffJurisdiction), addressed to the sector the
// receiving controller is logged on as (HandoffTarget) - the same thing SectorTagHandoff.GiveAway does when a
// sector changes hands. The receiving controller sees an ordinary handoff and accepts it.
public static class HandoffRouting
{
    public enum RouteKind
    {
        // Someone else covers the sector and can be handed to.
        Controller,
        // This controller holds the sector: there is no one to hand to.
        Mine,
        // Someone holds it, but a handoff cannot reach them (disconnected, or not yet visible on
        // the network). Reason says which.
        Unreachable,
        // Nobody covers it.
        Nobody
    }

    public sealed class Route
    {
        public Route(SectorsVolumes.Sector target, RouteKind kind, string? controller, SectorsVolumes.Sector? address, string reason, bool fromOzServer, bool dropped = false)
        {
            Dropped = dropped;
            Target = target;
            Kind = kind;
            Controller = controller;
            Address = address;
            Reason = reason;
            FromOzServer = fromOzServer;
        }

        // The sector the controller chose to hand to.
        public SectorsVolumes.Sector Target { get; }

        public RouteKind Kind { get; }

        // The callsign of whoever covers Target, when anyone does.
        public string? Controller { get; }

        // The sector the handoff is addressed to: the one Controller is logged on as. Null unless
        // Kind is Controller.
        public SectorsVolumes.Sector? Address { get; }

        // One line for the window: who it goes to, or why it cannot go.
        public string Reason { get; }

        // Whether Controller has disconnected, and the sector is only being kept for them.
        public bool Dropped { get; }

        // Whether Controller came from OzServer's record rather than from vatSys's online list.
        public bool FromOzServer { get; }

        public bool CanHandOff => Kind == RouteKind.Controller && Address != null;
    }

    // Who a handoff into target would go to, as things stand.
    public static Route Resolve(SectorsVolumes.Sector target, OzServerOwnershipTracker tracker) =>
        Resolve(target, tracker, PrimaryPosition.StaffedByOthers(Network.Me?.Callsign));

    // The same, with PrimaryPosition.StaffedByOthers worked out once by the caller: it walks every
    // controller online, and a window resolving every sector would otherwise do it per sector.
    public static Route Resolve(SectorsVolumes.Sector target, OzServerOwnershipTracker tracker,
        IReadOnlyList<(SectorsVolumes.Sector Sector, string Callsign)> staffedByOthers)
    {
        if (tracker.IsMine(target))
            return new Route(target, RouteKind.Mine, Network.Me?.Callsign, null, "You hold this sector", fromOzServer: true);

        if (tracker.ControlledByOthers.TryGetValue(target.Name, out var owner) && !string.IsNullOrEmpty(owner.Callsign))
        {
            if (owner.Dropped)
                return new Route(target, RouteKind.Unreachable, owner.Callsign, null,
                    $"Held for {owner.Callsign}, who has disconnected", fromOzServer: true, dropped: true);

            return ToController(target, owner.Callsign, fromOzServer: true,
                owner.External ? $"{owner.Callsign} (no plugin)" : owner.Callsign);
        }

        var staffing = staffedByOthers.FirstOrDefault(entry => entry.Sector.Equals(target));
        if (staffing.Callsign is { Length: > 0 } callsign)
            return ToController(target, callsign, fromOzServer: false, callsign);

        return new Route(target, RouteKind.Nobody, null, null, "Nobody is covering this sector", fromOzServer: false);
    }

    // Every sector vatSys's own window lists, each with the primary it is worked under: the one above
    // it in the same hands, or null when it stands on its own.
    public static List<(Route Route, Route? Under)> Sectors(OzServerOwnershipTracker tracker)
    {
        var staffing = PrimaryPosition.StaffedByOthers(Network.Me?.Callsign);
        var routes = SectorsVolumes.Sectors
            .Where(s => s.HandoffEligible)
            .Select(s => Resolve(s, tracker, staffing))
            .ToList();
        var all = Groups(routes);
        // Under a primary that stands on its own, not one that is itself under another.
        var standing = Groups(routes.Where(r => Cover(r, all) == null));
        return routes.Select(r => (r, Cover(r, standing))).ToList();
    }

    // The one of these to hand to for a sector: the primary it is worked under, or itself when it
    // stands on its own. Null when neither is listed.
    public static Route? Primary(SectorsVolumes.Sector sector, OzServerOwnershipTracker tracker, IReadOnlyList<(Route Route, Route? Under)> listed)
    {
        foreach (var entry in listed)
        {
            if (entry.Route.Target.Equals(sector))
                return entry.Under ?? entry.Route;
        }
        return Cover(Resolve(sector, tracker), Groups(listed.Where(l => l.Under == null).Select(l => l.Route)));
    }

    // The sectors among these that take others in, each with the callsigns of what it takes in, the
    // smallest first. Worked out once: the window checks every sector against every one of them.
    static List<(Route Route, HashSet<string> TakesIn)> Groups(IEnumerable<Route> routes) =>
        routes.Where(r => r.Target.SubSectors.Count > 0)
            .Select(r => (Route: r, TakesIn: new HashSet<string>(PrimaryPosition.CoveredBy(r.Target).Select(s => s.Callsign ?? ""))))
            .OrderBy(g => g.TakesIn.Count)
            .ToList();

    // The smallest group that takes this sector in and is in the same hands: held by the same
    // controller, or by nobody, as it is.
    static Route? Cover(Route route, List<(Route Route, HashSet<string> TakesIn)> groups)
    {
        var callsign = route.Target.Callsign ?? "";
        return groups.FirstOrDefault(g =>
            !g.Route.Target.Equals(route.Target)
            && g.Route.Kind == route.Kind
            && string.Equals(g.Route.Controller, route.Controller, StringComparison.OrdinalIgnoreCase)
            && g.TakesIn.Contains(callsign)
            // Two that take each other in: the first by name stands for both.
            && (!groups.Any(own => own.Route.Target.Equals(route.Target) && own.TakesIn.Contains(g.Route.Target.Callsign ?? ""))
                || string.Compare(g.Route.Target.Name, route.Target.Name, StringComparison.OrdinalIgnoreCase) < 0)).Route;
    }

    static Route ToController(SectorsVolumes.Sector target, string callsign, bool fromOzServer, string shownAs)
    {
        // MMI.HandoffJurisdiction sends a handoff only to a controller in Network.OnlineATC; for
        // anyone else it drops the aircraft from tracking instead (see "Deferred handoffs" in
        // SectorTagHandoff). OnlineATC lags a new connection by a few seconds.
        var address = HandoffTarget.For(callsign);
        if (address == null || !HandoffTarget.IsOnline(address))
            return new Route(target, RouteKind.Unreachable, callsign, null,
                $"{shownAs} - not visible on the network yet", fromOzServer);

        return new Route(target, RouteKind.Controller, callsign, address, shownAs, fromOzServer);
    }

    // Why this aircraft cannot be handed off by this controller right now, or null if it can.
    public static string? CannotHandOff(FDP2.FDR fdr)
    {
        if (!fdr.IsTrackedByMe)
            return $"{fdr.Callsign} is not under your jurisdiction";

        // vatSys does not cancel a handoff in progress: a second one would leave two controllers
        // offered the aircraft.
        if (fdr.HandoffSector != null
            && fdr.State is FDP2.FDR.FDRStates.STATE_HANDOVER or FDP2.FDR.FDRStates.STATE_HANDOVER_FIRST)
            return $"{fdr.Callsign} is already being handed to {fdr.HandoffSector.Name}";

        return null;
    }

    // Hands fdr to whoever route resolved to. Returns null when the handoff was sent, otherwise
    // why it was not. Re-resolves nothing: the caller resolves just before, so the route is current.
    public static string? HandOff(FDP2.FDR fdr, Route route, FdrSync fdrSync)
    {
        if (CannotHandOff(fdr) is { } refusal)
            return refusal;
        if (!route.CanHandOff)
            return route.Reason;

        // The label as it stands, sent before the handoff, as GiveAway does: the receiving client
        // reads OzServer's record the moment it accepts, and the update the handoff queues only goes
        // out on the next flush.
        fdrSync.PushNow(fdr);
        MMI.HandoffJurisdiction(fdr, route.Address!);

        ActionLog.Log("Tag",
            $"Handed {fdr.Callsign} to {route.Controller} ({route.Address!.Name}) for {route.Target.Name}"
            + (route.FromOzServer ? ", who holds it on OzServer" : ", who covers it on the network"),
            new
            {
                action = "sector_handoff",
                fdr_callsign = fdr.Callsign,
                target_sector = route.Target.Name,
                to_callsign = route.Controller,
                to_sector = route.Address.Name,
                from_ozserver = route.FromOzServer
            });
        return null;
    }

    // The sector the aircraft enters next on its route, as vatSys's own Handoff window works it out
    // (vatsys.HandoffWindow.LoadSectors): the first boundary crossing still ahead whose sector is not
    // the one controlling it now. Also skipped here: a sector this controller holds, which there is
    // nobody to hand to.
    //
    // vatSys then swaps a sector nobody is logged on as for the smallest online group covering it.
    // That is not done here: HandoffRouting.Resolve finds whoever covers the sector itself.
    public static SectorsVolumes.Sector? NextSector(FDP2.FDR fdr, OzServerOwnershipTracker tracker)
    {
        var controlling = fdr.ControllingSector;
        var now = DateTime.UtcNow;
        foreach (var segment in fdr.ParsedRoute.ToList())
        {
            if (segment.Type != FDP2.FDR.ExtractedRoute.Segment.SegmentTypes.ZPOINT
                || segment.Tag is not SectorsVolumes.Volume volume
                || segment.ETO <= now)
                continue;

            var sector = SectorsVolumes.FindSector(volume);
            // Read once and null-checked: vatSys's Sector.Equals throws on a null argument.
            if (sector == null || (controlling != null && controlling.Equals(sector)) || tracker.IsMine(sector))
                continue;

            return sector;
        }

        return null;
    }

    // vatSys's Handoff window's "Other": controllers online who hold none of the sectors listed,
    // handed to through a stand-in sector carrying their callsign, as vatSys does.
    public static List<NetworkATC> OtherControllers(IReadOnlyList<Route> listed) =>
        (Network.GetOnlineATCs ?? new List<NetworkATC>())
        .Where(atc => atc.IsRealATC
                      && !listed.Any(r => string.Equals(r.Controller, atc.Callsign, StringComparison.OrdinalIgnoreCase)))
        .OrderBy(atc => atc.Callsign, StringComparer.OrdinalIgnoreCase)
        .ToList();
}
