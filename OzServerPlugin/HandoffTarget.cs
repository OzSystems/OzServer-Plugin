using System;
using System.Collections.Generic;
using System.Linq;
using vatsys;

namespace OzServerPlugin;

// The sector to give vatSys to hand an aircraft to a controller OzServer names, by the callsign they
// are logged on with.
//
// vatSys addresses a handoff to a sector, and sends it to the controller online under exactly that
// sector's callsign (MMI.HandoffJurisdiction). A relief controller, ML__APP, holds ML_APP's sectors,
// but handing to the ML_APP sector looks for ML_APP: with nobody there the tag waited and then stayed
// where it was, and with ML_APP online as well it went to them instead.
//
// So a callsign that is no sector's own gets a stand-in sector carrying it, which is what vatSys makes
// for itself (SectorsVolumes.CreateDummySector): on the relief controller's client when they connect and
// when the handoff arrives, and on this one when they accept.
static class HandoffTarget
{
    public static SectorsVolumes.Sector? For(string? callsign)
    {
        if (string.IsNullOrWhiteSpace(callsign))
            return null;

        var sector = SectorsVolumes.Sectors.FirstOrDefault(s => string.Equals(s.Callsign, callsign, StringComparison.OrdinalIgnoreCase));
        if (sector != null)
            return sector;

        var own = callsign!.Trim().ToUpperInvariant();
        return new SectorsVolumes.Sector { Name = own, Callsign = own, FullName = SectorsVolumes.Sector.DUMMY_SECTOR_NAME };
    }

    // Whether the controller is in this client's Network.OnlineATC - the only condition under which
    // MMI.HandoffJurisdiction sends a handoff rather than dropping the aircraft. Compared as vatSys
    // does, exactly.
    public static bool IsOnline(SectorsVolumes.Sector target) =>
        (Network.GetOnlineATCs ?? new List<NetworkATC>())
            .Any(atc => string.Equals(atc.Callsign, target.Callsign, StringComparison.Ordinal));
}
