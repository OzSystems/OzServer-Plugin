using System.Drawing;
using System.Reflection;
using System.Windows.Forms;
using OzServerPlugin.Wpf;
using vatsys;

namespace OzServerPlugin;

// The example session every picture is taken from, and the windows opened in it.
//
// ML-BLA_CTR is working Benalla. Mungo has extended over Yarrowee, Gundagai and Armidale are
// staffed, and Huon is worked by a controller without the plugin. All of them are invented.
static class Scenarios
{
    const string Me = "ML-BLA_CTR";
    const int MyCid = 1000001;

    static readonly OzServerControlledSectorOwnerDto Mungo = new() { Cid = 1000002, Callsign = "ML-MUN_CTR" };
    static readonly OzServerControlledSectorOwnerDto Gundagai = new() { Cid = 1000003, Callsign = "ML-GUN_CTR" };
    static readonly OzServerControlledSectorOwnerDto Armidale = new() { Cid = 1000004, Callsign = "BN-ARL_CTR" };
    static readonly OzServerControlledSectorOwnerDto Huon = new() { Cid = 0, Callsign = "ML-HUO_CTR", External = true };

    static SectorsVolumes.Sector Sector(string name) => SectorsVolumes.Sectors.First(s => s.Name == name);

    static OzServerOwnershipTracker _tracker = null!;

    public static async Task RunAll()
    {
        Shots.SetOnline(new[]
        {
            ("ML-MUN_CTR", "Example Two"), ("ML-GUN_CTR", "Example Three"),
            ("BN-ARL_CTR", "Example Four"), ("ML-HUO_CTR", "Example Five"),
        });

        var owned = PrimaryPosition.CoveredBy(Sector("BLA"));
        if (!owned.Any(s => s.Name == "BLA"))
            owned.Insert(0, Sector("BLA"));
        Console.WriteLine("Owned: " + string.Join(",", owned.Select(s => s.Name)));

        var controlled = new Dictionary<string, OzServerControlledSectorOwnerDto>(StringComparer.OrdinalIgnoreCase);
        void Hold(string name, OzServerControlledSectorOwnerDto owner)
        {
            foreach (var sector in PrimaryPosition.CoveredBy(Sector(name)).Append(Sector(name)))
            {
                if (!owned.Any(o => o.Name == sector.Name) && !controlled.ContainsKey(sector.Name))
                    controlled[sector.Name] = owner;
            }
        }
        Hold("MUN", Mungo);
        Hold("YWE", Mungo);
        Hold("GUN", Gundagai);
        Hold("ARL", Armidale);
        Hold("HUO", Huon);
        Console.WriteLine("Controlled: " + string.Join(",", controlled.Select(p => $"{p.Key}>{p.Value.Callsign}")));

        Shots.Set(typeof(MMI), null, "sectorsControlled", owned.ToList());

        _tracker = new OzServerOwnershipTracker();
        var type = typeof(OzServerOwnershipTracker);
        Shots.Set(type, _tracker, "_owned", owned.ToList());
        Shots.Set(type, _tracker, "_controlled", controlled);
        Shots.Set(type, _tracker, "_hasBaseline", true);
        Shots.Set(type, _tracker, "PluginClients",
            new HashSet<string>(new[] { Me, Mungo.Callsign, Gundagai.Callsign, Armidale.Callsign }, StringComparer.OrdinalIgnoreCase));

        await Try("how-to menu entry", HowToMenuEntry);
        await Try("sectors window", SectorsWindow);
        await Try("prompts", Prompts);
        await Try("arrival list", ArrivalList);
        await Try("developer message", DeveloperMessage);
        await Try("developer reply", DeveloperReply);
        await Try("selcal debug", SelcalDebug);
        await Try("vscs", Vscs);
        await Try("handoff", Handoff);
    }

    static async Task Try(string what, Func<Task> scenario)
    {
        // WINDOWSHOTS_ONLY=vscs runs that one alone.
        if (Environment.GetEnvironmentVariable("WINDOWSHOTS_ONLY") is { Length: > 0 } only && only != what)
            return;

        try
        {
            await scenario();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{what}: {(ex as TargetInvocationException)?.InnerException ?? ex}");
        }
    }

    // ---- menu ---------------------------------------------------------------------------------

    // Not a picture: a check that the plugin puts "OzServer How-To" where it means to. The host
    // window is given a menu shaped like vatSys's Info menu, then one without it.
    static async Task HowToMenuEntry()
    {
        var menu = new MenuStrip { Name = "mainMenu" };
        var info = new ToolStripMenuItem("Info") { Name = "aISToolStripMenuItem" };
        info.DropDownItems.Add(new ToolStripMenuItem("About"));
        info.DropDownItems.Add(new ToolStripMenuItem("AIS Display"));
        info.DropDownItems.Add(new ToolStripSeparator { Name = "infoStripSeparator", Visible = false });
        menu.Items.Add(info);
        Shots.Host.Controls.Add(menu);
        Shots.Host.MainMenuStrip = menu;

        var plugin = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Plugin));
        Shots.Call(typeof(Plugin), plugin, "AddHowToButton");
        await Task.Delay(600);
        var last = info.DropDownItems.Cast<ToolStripItem>().Last();
        Console.WriteLine($"How-To entry: Info menu ends with \"{last.Text}\"; separator shown: {info.DropDownItems["infoStripSeparator"].Available}; entries: {info.DropDownItems.Count}");

        // A vatSys with no menu of that name: the entry goes under Tools through the plugin API.
        menu.Items.Remove(info);
        var before = (Shots.Get(typeof(MMI), null, "PluginMenuItems") as System.Collections.ICollection)?.Count ?? 0;
        Shots.Call(typeof(Plugin), plugin, "AddHowToButton");
        await Task.Delay(600);
        var after = (Shots.Get(typeof(MMI), null, "PluginMenuItems") as System.Collections.ICollection)?.Count ?? 0;
        var fallback = ((System.Collections.IEnumerable)Shots.Get(typeof(MMI), null, "PluginMenuItems")!).Cast<vatsys.Plugin.CustomToolStripMenuItem>().LastOrDefault();
        Console.WriteLine($"How-To entry without an Info menu: plugin menu items {before} -> {after}; category: {fallback?.Category}; text: \"{fallback?.Item.Text}\"");

        Shots.Host.MainMenuStrip = null;
        Shots.Host.Controls.Remove(menu);
        menu.Dispose();
    }

    // ---- Sectors window -----------------------------------------------------------------------

    static async Task SectorsWindow()
    {
        var window = new OzServerSectorsWindow(_tracker, new PendingSectorGhosts(_tracker), new RequestedSectorOverlay(_tracker));
        var type = typeof(OzServerSectorsWindow);
        window.Show(Shots.Host);
        Shots.SquareCorners(window);

        // The window asks OzServer every two seconds while it is open. Here that can only fail.
        ((System.Windows.Forms.Timer)Shots.Get(type, window, "_pollTimer")!).Stop();
        await Task.Delay(600);
        Open(window, "_currSectorsView", "Centre", "BLA");
        Open(window, "_availSectorsView", "Centre");
        await Task.Delay(300);
        Shots.Save(window, "sectors-window");

        // Not a picture: a rebuild of a list (every poll that changes it) keeps where it is scrolled.
        var available = (SectorTree)Shots.Get(type, window, "_availSectorsView")!;
        available.ScrollOffset = 8;
        await Task.Delay(200);
        var before = available.ScrollOffset;
        Shots.Set(type, window, "_availableTreeSignature", null);
        Shots.Call(type, window, "PopulateAvailableList");
        await Task.Delay(300);
        Console.WriteLine($"Available list scrolled to row {before}, rebuilt, now at row {available.ScrollOffset}");
        available.ScrollOffset = 0;
        await Task.Delay(200);

        // Controlled: who holds what.
        var modes = type.GetNestedType("SectorListMode", BindingFlags.NonPublic)!;
        Shots.Call(type, window, "SetSectorListMode", Enum.Parse(modes, "Controlled"));
        await Task.Delay(400);
        Open(window, "_availSectorsView", "Centre");
        Open(window, "_availSectorsView", "Centre", "MUN");
        await Task.Delay(300);
        Shots.Save(window, "sectors-window-controlled");

        // A request staged for Yarrowee, which Mungo holds: not sent until Apply Changes.
        // Staging asks VscsLines whether the sector is HF, which needs vatSys's audio, and this host
        // has none: the picture is skipped then, rather than every scene after it.
        try
        {
            Shots.Call(type, window, "StageSectorChange", Sector("YWE"), true);
            await Task.Delay(400);
            Shots.Save(window, "sectors-window-request-staged");
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"request staged: {(ex as TargetInvocationException)?.InnerException?.Message ?? ex.Message}");
        }
        Shots.Call(type, window, "DiscardStagedChanges");

        // The same request once sent, waiting on Mungo.
        var yarrowee = Sector("YWE");
        ApplyRequests(new OzServerMyRequestsDto
        {
            ByMe =
            {
                new OzServerSectorOwnershipRequestDto
                {
                    Id = 501, SectorId = 1, GroupId = "example-1",
                    RequestingCid = MyCid, RequestingCallsign = Me,
                    TargetCid = Mungo.Cid, TargetCallsign = Mungo.Callsign,
                    Sector = new OzServerSectorDto { Id = 1, Name = yarrowee.Name, FullName = yarrowee.FullName },
                }
            }
        });
        await Task.Delay(400);
        Shots.Save(window, "sectors-window-request-sent");

        // And one arriving: the controller logging on to a sector Benalla covers asks for it.
        Shots.Call(type, window, "SetSectorListMode", Enum.Parse(modes, "Available"));
        await Task.Delay(300);
        Open(window, "_availSectorsView", "Centre");
        var wanted = _tracker.Owned.FirstOrDefault(s => s.Name != "BLA" && s.Callsign != null && s.Callsign.EndsWith("_CTR", StringComparison.Ordinal))
                     ?? _tracker.Owned.First(s => s.Name != "BLA");
        ApplyRequests(new OzServerMyRequestsDto
        {
            FromMe =
            {
                new OzServerSectorOwnershipRequestDto
                {
                    Id = 502, SectorId = 2, GroupId = "example-2",
                    RequestingCid = 1000006, RequestingCallsign = wanted.Callsign ?? "ML-ELW_CTR",
                    TargetCid = MyCid, TargetCallsign = Me,
                    Sector = new OzServerSectorDto { Id = 2, Name = wanted.Name, FullName = wanted.FullName },
                }
            }
        });
        await Task.Delay(400);

        var requested = (SectorTree)Shots.Get(type, window, "_requestedChangesView")!;
        var heading = requested.Nodes.FirstOrDefault(n => n.Text.Contains("Release Sector Jurisdiction"));
        if (heading?.Nodes.Count > 0)
            requested.SelectedNode = heading.Nodes[0];
        await Task.Delay(700);
        Shots.Save(window, "incoming-request");

        ApplyRequests(new OzServerMyRequestsDto());
        await Task.Delay(200);
        window.Hide();
    }

    // Opens a row the way a click on it does: the category, then the sector under it by name.
    static void Open(Form window, string view, string category, string? sector = null)
    {
        var tree = (SectorTree)Shots.Get(window.GetType(), window, view)!;
        var node = tree.Nodes.FirstOrDefault(n => n.Text.Contains(category));
        if (node != null && sector != null)
            node = node.Nodes.FirstOrDefault(n => (n.Tag as SectorsVolumes.Sector)?.Name == sector);
        if (node == null || node.IsExpanded)
            return;
        Shots.Call(window.GetType(), window, "ToggleNodeExpansion", tree, node);
    }

    static void ApplyRequests(OzServerMyRequestsDto requests) =>
        Shots.Call(typeof(OzServerOwnershipTracker), _tracker, "ApplyRequests", requests);

    // ---- prompts and notices ------------------------------------------------------------------

    static async Task Prompts()
    {
        var type = typeof(OzServerOwnershipTracker);

        // Pressing transmit on Yarrowee, which Mungo holds.
        var yarrowee = Sector("YWE");
        var contested = PrimaryPosition.CoveredBy(yarrowee).Append(yarrowee)
            .GroupBy(s => s.Name).Select(g => g.First())
            .Where(s => _tracker.ControlledByOthers.ContainsKey(s.Name))
            .Select(s => new OzServerSectorConflictDto { Sector = s.Name, Owner = _tracker.ControlledByOthers[s.Name] })
            .ToList();
        await Shoot("request-prompt", () => Shots.Call(type, _tracker, "HandleConflictAsync", yarrowee, (IReadOnlyList<OzServerSectorConflictDto>)contested));

        // Taking Huon from a controller who is not on OzServer.
        var huon = Sector("HUO");
        var held = PrimaryPosition.CoveredBy(huon).Append(huon)
            .GroupBy(s => s.Name).Select(g => g.First())
            .Where(s => _tracker.ControlledByOthers.TryGetValue(s.Name, out var owner) && owner.External)
            .Select(s => new OzServerSectorConflictDto { Sector = s.Name, Owner = _tracker.ControlledByOthers[s.Name] })
            .ToList();
        await Shoot("take-sectors", () => _tracker.ConfirmTakeDroppedAsync(held, askAgain: true));

        // The same question for a controller whose connection dropped.
        var until = DateTime.UtcNow.AddMinutes(2);
        var dropped = new OzServerControlledSectorOwnerDto
        {
            Cid = Gundagai.Cid, Callsign = Gundagai.Callsign, Dropped = true,
            LastSeenAt = DateTime.UtcNow.AddMinutes(-1), ReleasedAt = until,
        };
        var gundagai = Sector("GUN");
        var heldDropped = new List<OzServerSectorConflictDto> { new() { Sector = gundagai.Name, Owner = dropped } };
        await Shoot("take-sectors-disconnected", () => _tracker.ConfirmTakeDroppedAsync(heldDropped, askAgain: true));

        // Logging on to Benalla while Gundagai is covering it.
        var position = _tracker.Owned.Select(s => s.Name).ToList();
        await Shoot("own-position-prompt", () =>
        {
            new PositionRequestPrompt(_ => Gundagai.Callsign, _ => Task.CompletedTask).Offer(position, heldBefore: false);
            return null;
        });

        // Back on Brisbane Approach a minute later, with Inverell holding all seven sectors.
        var brisbane = new[] { "BAN", "BAS", "BDN", "BDS", "SHN", "BAC", "BAB" };
        await Shoot("held-before-prompt", () =>
        {
            new PositionRequestPrompt(_ => "BN-INL_CTR", _ => Task.CompletedTask).Offer(brisbane, heldBefore: true);
            return null;
        });

        // The other side of it: Brisbane Approach logs off while Inverell is on.
        await Shoot("sectors-passed", () =>
        {
            new PassedSectorsNotice(_ => true).Add(brisbane.Select(name => (name, "BN_APP")).ToList());
            return null;
        }, settle: 2600);

        // A sector held by a controller without the plugin, when it is asked for rather than taken.
        var nl = Environment.NewLine;
        await Shoot("external-notice", () =>
        {
            var notice = new SectorNoticeWindow(
                $"This sector is controlled by {Huon.Callsign}, who is not using the OzServer plugin:" + nl + nl
                + SectorDescription.Describe(huon.Name) + nl + nl
                + $"OzServer can't request or hand over sectors with them. Coordinate with {Huon.Callsign} directly, and hand off tags manually.",
                "Controller not using OzServer");
            notice.Show(Shots.Host);
            return null;
        });

        // Melbourne Approach logs on without the plugin while this controller has their sectors.
        await Shoot("give-sectors", () =>
        {
            var theirs = PrimaryPosition.CoveredBy(Sector("MAE")).Where(s => s.Name != "MDN").ToList();
            var window = new SectorOfferWindow((string)Shots.Static(typeof(SectorOfferPrompt), "Message", "ML_APP", theirs)!, "Give sectors");
            window.SetSectors(theirs.Select(s => (s.Name, SectorDescription.Describe(s))).ToList());
            ((System.Windows.Controls.StackPanel)((OzServerPlugin.Wpf.MessageView)Shots.Get(typeof(SectorMessageWindow), window, "_view")!).FindName("Choices")!)
                .Children.OfType<System.Windows.Controls.CheckBox>().Last().IsChecked = false;
            window.Show(Shots.Host);
            return null;
        });

        // The update notice, for the version this build is.
        var running = Assembly.GetExecutingAssembly().GetName().Version!;
        await Shoot("update-window", () => Shots.Static(typeof(PluginUpdater), "AnnounceAsync", running, running));

        // The notice after an update that was applied as vatSys started, from the version before.
        var previous = new Version(running.Major, running.Minor, Math.Max(0, running.Build - 1));
        await Shoot("update-applied-window", () => Shots.Static(typeof(PluginUpdater), "AnnounceAppliedAsync", previous));
    }

    // Opens whatever `open` opens, saves each new window, and closes it again.
    static async Task Shoot(string name, Func<object?> open, int settle = 900)
    {
        var before = Application.OpenForms.Cast<Form>().ToList();
        try
        {
            open();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"{name}: {(ex as TargetInvocationException)?.InnerException ?? ex}");
        }

        await Task.Delay(settle);

        var opened = Application.OpenForms.Cast<Form>().Where(f => !before.Contains(f) && f.Visible).ToList();
        if (opened.Count == 0)
            Console.Error.WriteLine($"{name}: no window opened");

        for (var i = 0; i < opened.Count; i++)
        {
            Shots.SquareCorners(opened[i]);
            await Task.Delay(150);
            Shots.Save(opened[i], i == 0 ? name : $"{name}-{i + 1}");
        }

        foreach (var form in opened)
            form.Close();
        await Task.Delay(300);
    }

    // ---- other windows ------------------------------------------------------------------------

    static async Task ArrivalList()
    {
        var now = DateTime.UtcNow;
        DateTime At(int minutes) => new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0, DateTimeKind.Utc).AddMinutes(minutes);

        var list = new OzServerArrivalListDto
        {
            Ades = "YSSY",
            Viewers = 3,
            ViewerCallsigns = { "ML-BLA_CTR", "ML-GUN_CTR", "SY_APP" },
            Fmp = new OzServerArrivalFmpDto { Position = "SY_FMP", Online = true, Callsign = "SY_FMP" },
            CanMove = false,
            Flights =
            {
                new() { Callsign = "QFA438", SeqIndex = -1, Eta = At(41), AircraftType = "B738", AircraftWake = "M" },
                new() { Callsign = "RXA6117", SeqIndex = -1, Eta = At(44), AircraftType = "SF34", AircraftWake = "M" },
                new() { Callsign = "VOZ855", SeqIndex = 5, Eta = At(33), AircraftType = "B738", AircraftWake = "M", GlobalOpData = "16R" },
                new() { Callsign = "QFA12", SeqIndex = 4, Eta = At(29), AircraftType = "A388", AircraftWake = "J", GlobalOpData = "16R" },
                new() { Callsign = "JST513", SeqIndex = 3, Eta = At(26), AircraftType = "A320", AircraftWake = "M", GlobalOpData = "16L" },
                new() { Callsign = "UAE412", SeqIndex = 2, Eta = At(22), AircraftType = "A388", AircraftWake = "J", GlobalOpData = "16R" },
                new() { Callsign = "QLK212D", SeqIndex = 1, Eta = At(19), AircraftType = "DH8D", AircraftWake = "M", GlobalOpData = "16L" },
                new() { Callsign = "QFA426", SeqIndex = 0, Eta = At(15), AircraftType = "B738", AircraftWake = "M", GlobalOpData = "16R" },
            }
        };

        // Each callsign is drawn in the colour of its track on this controller's scope, so the
        // flights are given one: mine, coming to me, being handed off, or somebody else's.
        Track("VOZ855", MMI.HMIStates.Announced);
        Track("QFA12", MMI.HMIStates.Jurisdiction);
        Track("JST513", MMI.HMIStates.Jurisdiction);
        Track("UAE412", MMI.HMIStates.HandoverOut);
        foreach (var other in new[] { "QFA438", "RXA6117", "QLK212D", "QFA426" })
            Track(other, MMI.HMIStates.NonJurisdiction);

        await Shoot("arrival-list", () =>
        {
            var window = new ArrivalListWindow("YSSY", new ArrivalListSync());
            window.Show(Shots.Host);
            window.ClientSize = new Size(window.ClientSize.Width, 330);
            window.Apply(list);
            return null;
        });
    }

    static void Track(string callsign, MMI.HMIStates state)
    {
        var fdr = (FDP2.FDR)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FDP2.FDR));
        Shots.Set(typeof(FDP2.FDR), fdr, "callsign", callsign);
        ((List<FDP2.FDR>)Shots.Get(typeof(FDP2), null, "fdrs")!).Add(fdr);

        var track = (Track)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Track));
        track.State = state;
        var tracks = (System.Collections.Concurrent.ConcurrentDictionary<object, Track>)Shots.Get(typeof(MMI), null, "AircraftTracks")!;
        tracks.TryAdd(fdr, track);
    }

    static async Task DeveloperMessage()
    {
        await Shoot("developer-message", () =>
        {
            var window = new DeveloperMessageWindow(new OzServerDeveloperMessageDto
            {
                Id = 1,
                Title = "Server restart at 1200Z",
                Body = "OzServer will restart at 1200Z for an update. It takes about a minute, and your sectors and tags are kept while it does.",
                AllowReply = true,
                SentBy = "OzServer Dev Team",
                CreatedAt = DateTime.UtcNow,
            });
            window.Show(Shots.Host);
            return null;
        });
    }

    // Typed into, as well as pictured: the reply box is WPF inside vatSys's WinForms frame, and
    // the keys have to get through to it.
    static async Task DeveloperReply()
    {
        var window = new DeveloperReplyWindow("Server restart at 1200Z", _ => Task.FromResult<string?>("OzServer is not answering"));
        window.Show(Shots.Host);
        Shots.SquareCorners(window);
        window.Activate();
        await Task.Delay(600);
        Shots.Save(window, "developer-reply");

        SendKeys.SendWait("Thanks, noted.");
        await Task.Delay(300);
        Shots.Save(window, "developer-reply-typed");

        // Send, against a server that refuses it: the reason shows and the text stays.
        var view = (DeveloperReplyView)Shots.Get(typeof(DeveloperReplyWindow), window, "_view")!;
        view.SendButton.RaiseEvent(new System.Windows.RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
        await Task.Delay(300);
        Shots.Save(window, "developer-reply-failed");
        window.Close();
        await Task.Delay(300);
    }

    // A code typed and Return pressed, which runs Check.
    static async Task SelcalDebug()
    {
        var window = new SelcalDebugWindow();
        window.Show(Shots.Host);
        Shots.SquareCorners(window);
        window.Activate();
        await Task.Delay(600);

        var view = (SelcalDebugView)Shots.Get(typeof(SelcalDebugWindow), window, "_view")!;
        view.Code.Focus();
        await Task.Delay(200);
        SendKeys.SendWait("at1z{ENTER}");
        await Task.Delay(400);
        Shots.Save(window, "selcal-debug");
        window.Close();
        await Task.Delay(300);
    }

    // ---- vscs ---------------------------------------------------------------------------------

    // vatSys's own VSCS, with Gundagai extending over Benalla, Mungo and Huon. Before and after the
    // extended sectors are added, during a call, and as clicked.
    static async Task Vscs()
    {
        var type = typeof(OzServerOwnershipTracker);
        var (owned, controlledBefore) = (Shots.Get(type, _tracker, "_owned"), Shots.Get(type, _tracker, "_controlled"));
        var assembly = typeof(MMI).Assembly;
        var online = new[] { "ML-GUN_CTR", "BN-ARL_CTR", "BN-TSN_FSS", "ML_APP", "SY_TWR" };
        Shots.SetOnline(online.Select(c => (c, "Example")).ToArray());

        var controlled = new Dictionary<string, OzServerControlledSectorOwnerDto>(StringComparer.OrdinalIgnoreCase);
        void Hold(string callsign, params string[] sectors)
        {
            foreach (var sector in sectors.SelectMany(s => PrimaryPosition.CoveredBy(Sector(s))))
                if (!controlled.ContainsKey(sector.Name))
                    controlled[sector.Name] = new OzServerControlledSectorOwnerDto { Cid = 1000009, Callsign = callsign };
        }
        // Approach holding an enroute sector, and a flight service station another: neither shows.
        Hold("ML_APP", "MAE", "HYD");
        Hold("BN-TSN_FSS", "TSN", "ASP");
        Hold("ML-GUN_CTR", "GUN", "BLA", "MUN", "HUO");
        Hold("BN-ARL_CTR", "ARL");
        Shots.Set(type, _tracker, "_owned", new List<SectorsVolumes.Sector>());
        Shots.Set(type, _tracker, "_controlled", controlled);

        // The lines vatSys would have made (Audio.UpdateVSCSLines).
        var audio = System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Audio));
        var make = typeof(VSCSLine).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).Single();
        var lines = new List<VSCSLine>();
        foreach (var atc in Network.GetOnlineATCs)
            foreach (var kind in new[] { VSCSLineTypes.Coldline, VSCSLineTypes.Hotline })
                lines.Add((VSCSLine)make.Invoke(new object[] { atc, kind, atc.Callsign, false }));
        Shots.Set(typeof(Audio), audio, "vscsLines", lines);
        Shots.Set(typeof(Audio), audio, "vscsFrequencies", new List<VSCSFrequency>());
        Shots.Set(typeof(Audio), null, "Instance", audio);
        // Calls possible, or every button is greyed: voice connected, at both ends.
        HarmonyLoader.Install();
        VoiceConnected();

        var window = (Form)Activator.CreateInstance(assembly.GetType("vatsys.VSCSWindow", true)!, true)!;
        window.ClientSize = new Size(700, 480);
        window.Location = new Point(100, 100);
        window.Show(Shots.Host);
        await Task.Delay(700);
        Shots.SquareCorners(window);
        Shots.SaveScreen(window, "vscs-vatsys");

        VscsExtendedSectors.Install(_tracker);
        await Task.Delay(1200);
        Shots.SaveScreen(window, "vscs-extended");

        var control = Shots.Get(window.GetType(), window, "vscsControl")!;
        var extras = (System.Collections.IEnumerable)Shots.Get(typeof(VscsExtendedSectors), null, "_extras")!;
        foreach (var extra in extras)
        {
            var (real, shown) = ((VSCSLine)Shots.Get(extra.GetType(), extra, "Real")!, (VSCSLine)Shots.Get(extra.GetType(), extra, "Shown")!);
            Console.WriteLine($"VSCS extra: {shown.Type} {shown.Sector.Name} {Shots.Get(extra.GetType(), extra, "HeldBy")} -> {real.Type} {real.Name}");
        }
        // What a click on each button reaches: only ever a line vatSys has.
        var spots = ((System.Collections.IEnumerable)Shots.Get(control.GetType(), control, "clickspots")!).Cast<object>()
            .Select(s => Shots.Get(s.GetType(), s, "Id")).OfType<VSCSLine>().ToList();
        Console.WriteLine($"VSCS buttons: {spots.Count}; all vatSys's own lines: {spots.All(lines.Contains)}; to GUN: {spots.Count(l => l.Name == "ML-GUN_CTR")}; Audio.VSCSLines still {Audio.VSCSLines.Count} of {lines.Count}");

        // Calls with Gundagai, made by clicking. Only the button pressed is lit, whichever it was.
        var gun = lines.Single(l => l.Name == "ML-GUN_CTR" && l.Type == VSCSLineTypes.Coldline);
        FakeCalls();
        async Task Click(string sector)
        {
            var known = (System.Collections.IDictionary)Shots.Get(typeof(VscsExtendedSectors), null, "_spots")!;
            var spot = ((System.Collections.IEnumerable)Shots.Get(control.GetType(), control, "clickspots")!).Cast<object>().First(s =>
                ReferenceEquals(Shots.Get(s.GetType(), s, "Id"), gun)
                && (known.Contains(s) ? ((VSCSLine)Shots.Get(known[s]!.GetType(), known[s]!, "Shown")!).Sector.Name : "GUN") == sector);
            var area = Shots.Get(spot.GetType(), spot, "Area")!;
            float Of(string edge) => (float)Shots.Get(area.GetType(), area, edge)!;
            control.GetType().GetMethod("OnMouseUp", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(control, new object[]
                { new MouseEventArgs(MouseButtons.Left, 1, (int)(Of("Left") + Of("Right")) / 2, (int)(Of("Top") + Of("Bottom")) / 2, 0) });
            await Task.Delay(700);
        }
        string Lit()
        {
            var closed = (System.Collections.IDictionary)Shots.Get(typeof(VscsExtendedSectors), null, "_closed")!;
            var lit = ((System.Collections.IEnumerable)Shots.Get(typeof(VscsExtendedSectors), null, "_extras")!).Cast<object>()
                .Select(e => (VSCSLine)Shots.Get(e.GetType(), e, "Shown")!)
                .Concat(lines.Where(l => !closed.Contains(l))).Where(l => l.State != VSCSLineStates.Closed).Select(l => $"{l.Sector.Name} {l.Type}");
            return $"line {gun.State}, lit: {string.Join(", ", lit)}";
        }
        await Click("MUN");
        Shots.SaveScreen(window, "vscs-call");
        Console.WriteLine("VSCS MUN pressed: " + Lit());
        await Click("HUO");
        Console.WriteLine("VSCS then HUO: " + Lit());
        await Click("GUN");
        Console.WriteLine("VSCS then GUN: " + Lit());
        await Click("MUN");
        Console.WriteLine("VSCS then MUN again: " + Lit());
        await Click("GUN");
        Console.WriteLine("VSCS GUN pressed: " + Lit());
        await Click("GUN");
        Shots.Set(typeof(VSCSLine), gun, "state", VSCSLineStates.Inbound);
        await Task.Delay(700);
        Console.WriteLine("VSCS GUN ringing: " + Lit());
        await Click("BLA");
        Console.WriteLine("VSCS answered on BLA: " + Lit());
        await Click("BLA");
        Console.WriteLine("VSCS BLA again: " + Lit());

        // The page is hidden during a call on MUN, which ends; the next is made elsewhere (the VSCS Extension
        // does both). It is on GUN's own button when the page is back, not MUN's.
        SetLine(gun, VSCSLineStates.Closed);
        await Click("MUN");
        Console.WriteLine("VSCS MUN pressed, then hidden: " + Lit());
        window.Hide();
        SetLine(gun, VSCSLineStates.Closed);
        SetLine(gun, VSCSLineStates.Open);
        window.Show();
        await Task.Delay(700);
        Console.WriteLine("VSCS shown during the next call: " + Lit());
        SetLine(gun, VSCSLineStates.Closed);

        // Benalla goes to its own controller, and Gundagai keeps SNO, one of its subsectors.
        foreach (var sector in PrimaryPosition.CoveredBy(Sector("BLA")).Where(s => s.Name != "MAE"))
            controlled.Remove(sector.Name);
        foreach (var sector in PrimaryPosition.CoveredBy(Sector("SNO")))
            controlled[sector.Name] = new OzServerControlledSectorOwnerDto { Cid = 1000009, Callsign = "ML-GUN_CTR" };
        Shots.Set(typeof(VscsExtendedSectors), null, "_stale", true);
        await Task.Delay(700);
        Console.WriteLine("VSCS after BLA is handed on, SNO kept: " + string.Join(", ", VscsExtendedSectors.ExtendedBy("ML-GUN_CTR", _tracker).Select(s => s.Name)));

        // Disabled: vatSys's page again.
        Shots.Set(typeof(OzServerMode), null, "_disabled", true);
        await Task.Delay(700);
        var disabled = ((System.Collections.IEnumerable)Shots.Get(control.GetType(), control, "clickspots")!).Cast<object>().Count(s => Shots.Get(s.GetType(), s, "Id") is VSCSLine);
        Console.WriteLine($"VSCS while disabled: {disabled} buttons for {lines.Count} lines; failed: {Shots.Get(typeof(VscsExtendedSectors), null, "_failed")}");
        Shots.Set(typeof(OzServerMode), null, "_disabled", false);

        // Its repaint timer would otherwise run on, and vatSys take the rest for a session with voice.
        ((System.Timers.Timer)Shots.Get(control.GetType(), control, "flashTimer")!).Dispose();
        window.Dispose();
        Shots.Set(typeof(Audio), null, "Instance", null);
        Shots.Set(type, _tracker, "_owned", owned);
        Shots.Set(type, _tracker, "_controlled", controlledBefore);
    }

    // Kept apart: compiling a method loads what it uses, and this uses Harmony.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void VoiceConnected()
    {
        var yes = new HarmonyLib.HarmonyMethod(typeof(Scenarios), nameof(Yes));
        var harmony = new HarmonyLib.Harmony("windowshots.voice");
        harmony.Patch(typeof(MMI).Assembly.GetType("vatsys.Mumble", true)!.GetProperty("IsConnected")!.GetGetMethod(), prefix: yes);
        harmony.Patch(typeof(NetworkATC).GetProperty("Mumble")!.GetGetMethod(), prefix: yes);
    }

    // Calls that go nowhere: only the line's state changes.
    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    static void FakeCalls()
    {
        var harmony = new HarmonyLib.Harmony("windowshots.calls");
        foreach (var (method, fake) in new[] { ("OutboundVSCSLine", nameof(LineOpen)), ("OpenVSCSLine", nameof(LineOpen)), ("CloseVSCSLine", nameof(LineClosed)) })
            harmony.Patch(typeof(Audio).GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance), prefix: new HarmonyLib.HarmonyMethod(typeof(Scenarios), fake));
    }

    static bool LineOpen(VSCSLine __0) => SetLine(__0, VSCSLineStates.Open);
    static bool LineClosed(VSCSLine __0) => SetLine(__0, VSCSLineStates.Closed);

    static bool SetLine(VSCSLine line, VSCSLineStates state)
    {
        // The property, as vatSys does: it raises StateChanged.
        typeof(VSCSLine).GetProperty(nameof(VSCSLine.State))!.SetValue(line, state);
        return false;
    }

    static bool Yes(ref bool __result)
    {
        __result = true;
        return false;
    }

    // ---- handoff ------------------------------------------------------------------------------

    // Who holds what, one example at a time: vatSys's own MMI.OpenHandoffMenu is called for an aircraft
    // of ours, as a click on the strip's controller field calls it, and OzServer's Handoff window
    // should be what opens. Nothing is handed off here - that would send a handoff over the fake
    // connection.
    static List<string> _vatSysLists = new();

    static async Task Handoff()
    {
        var voz = Mine("VOZ1234", into: "YWE");
        Mine("QFA401", into: null);

        Shots.Host.BeginInvoke(new Action(() => MMI.OpenHandoffMenu(voz)));
        await Task.Delay(900);
        if (Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.GetType().FullName == "vatsys.HandoffWindow") is { } vatSys)
        {
            Shots.SquareCorners(vatSys);
            Shots.Save(vatSys, "handoff-window-vatsys");
            _vatSysLists = ((List<SectorsVolumes.Sector>)Shots.Get(vatSys.GetType(), vatSys, "sectors")!).Select(s => s.Name).OrderBy(n => n).ToList();
            vatSys.Close();
        }
        await Task.Delay(400);

        // No FdrSync of its own: nothing here pushes, and its constructor would start timers.
        var fdrSync = (FdrSync)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(FdrSync));
        HandoffWindowSwap.Install((fdr, at) => new SectorHandoffWindow(fdr, _tracker, fdrSync, at));

        await HandoffExample("isa-extending", "INL", new[] { "GUN" }, ("BN-ISA_CTR", new[] { "ISA", "INL", "ARL", "MNN", "WOL" }));
        await HandoffExample("wol-split", "CBE", new[] { "GUN", "WOL" }, ("ML-BLA_CTR", new[] { "BLA", "SNO" }));
        await HandoffExample("bla-has-both", "WOL", new[] { "GUN" }, ("ML-BLA_CTR", new[] { "BLA", "SNO" }));
        await HandoffExample("bla-extending-gun", "KAT", new[] { "BLA", "GUN" }, ("ML__APP", new[] { "MAE" }), ("ML-HUO_CTR", new[] { "HUO" }));
        await HandoffExample("nobody-next", "ARL", new[] { "GUN" }, ("ML-BLA_CTR", new[] { "BLA" }), ("ML-SNO_CTR", new[] { "SNO" }));
        // Into Armidale's airspace through its subsector Moree.
        await HandoffExample("mor-arl-online", "MOR", new[] { "INL" }, ("BN-ARL_CTR", new[] { "ARL" }));
        await HandoffExample("mor-isa-extending", "MOR", new[] { "INL" }, ("BN-ISA_CTR", new[] { "ISA", "ARL" }));
        await HandoffExample("mor-own-controller", "MOR", new[] { "INL" }, ("BN-ARL_CTR", new[] { "ARL" }), ("BN-MOR_CTR", new[] { "MOR" }));
        await HandoffExample("mor-nobody", "MOR", new[] { "INL" }, ("ML-GUN_CTR", new[] { "GUN" }));
        // A Melbourne departure leaving the TMA for Eildon Weir, with Benalla online and without.
        await HandoffExample("mae-bla-online", "ELW", new[] { "MAE" }, ("ML-BLA_CTR", new[] { "BLA" }));
        await HandoffExample("mae-nobody-above", "ELW", new[] { "MAE" }, ("ML-GUN_CTR", new[] { "GUN" }));
        // Oxley into Yarrowee, both Mungo's subsectors.
        await HandoffExample("ywe-under-mun", "YWE", new[] { "GUN" }, ("ML-MUN_CTR", new[] { "MUN" }));
        await HandoffExample("ywe-has-elw", "ELW", new[] { "GUN" }, ("ML-BLA_CTR", new[] { "BLA" }), ("ML-YWE_CTR", new[] { "YWE", "ELW" }));

        // Disabled: vatSys's own.
        Shots.Set(typeof(OzServerMode), null, "_disabled", true);
        Shots.Host.BeginInvoke(new Action(() => MMI.OpenHandoffMenu(voz)));
        await Task.Delay(900);
        var theirs = Application.OpenForms.Cast<Form>().FirstOrDefault(f => f.GetType().FullName == "vatsys.HandoffWindow");
        Console.WriteLine($"Handoff while disabled: vatSys's own opens: {theirs != null}; OzServer's: {Application.OpenForms.OfType<SectorHandoffWindow>().Any()}");
        theirs?.Close();
        Shots.Set(typeof(OzServerMode), null, "_disabled", false);
        await Task.Delay(300);
    }

    // Each holder is given the sectors named and, as OzServer does, everything under them nobody
    // else was named for.
    static async Task HandoffExample(string name, string next, string[] mine, params (string Callsign, string[] Sectors)[] others)
    {
        var type = typeof(OzServerOwnershipTracker);
        var named = new HashSet<string>(mine.Concat(others.SelectMany(o => o.Sectors)));
        List<SectorsVolumes.Sector> Expand(IEnumerable<string> sectors) => sectors
            .SelectMany(s => PrimaryPosition.CoveredBy(Sector(s)).Where(c => c.Name == s || !named.Contains(c.Name)))
            .Distinct().ToList();
        var controlled = new Dictionary<string, OzServerControlledSectorOwnerDto>(StringComparer.OrdinalIgnoreCase);
        foreach (var other in others)
            foreach (var sector in Expand(other.Sectors))
                controlled[sector.Name] = new OzServerControlledSectorOwnerDto { Cid = 1000009, Callsign = other.Callsign };
        var under = new HashSet<string>(controlled.Keys);
        Shots.Set(type, _tracker, "_owned", Expand(mine).Where(s => !under.Contains(s.Name)).ToList());
        Shots.Set(type, _tracker, "_controlled", controlled);
        Shots.SetOnline(others.Select(o => (o.Callsign, "Example")).ToArray());

        var fdr = Mine("VOZ" + name.Length, into: next);
        Cursor.Position = new Point(Shots.Host.Left + 300, Shots.Host.Top + 200);
        Shots.Host.BeginInvoke(new Action(() => MMI.OpenHandoffMenu(fdr)));
        await Task.Delay(1000);
        var theirs = Application.OpenForms.Cast<Form>().Any(f => f.GetType().FullName == "vatsys.HandoffWindow");
        if (Application.OpenForms.OfType<SectorHandoffWindow>().FirstOrDefault() is not { } ours)
        {
            Console.WriteLine($"Handoff {name}: OzServer's window did not open (vatSys's: {theirs})");
            return;
        }
        var sectors = (List<(HandoffRouting.Route Route, HandoffRouting.Route? Under)>)Shots.Get(typeof(SectorHandoffWindow), ours, "_sectors")!;
        var routes = sectors.Where(s => s.Under == null).Select(s => s.Route).ToList();
        var sameList = sectors.Select(s => s.Route.Target.Name).OrderBy(n => n).SequenceEqual(_vatSysLists);
        var chosen = (HandoffRouting.Route?)Shots.Get(typeof(SectorHandoffWindow), ours, "_next");
        Console.WriteLine($"Handoff {name}: {string.Join("  ", routes.Where(r => r.Kind != HandoffRouting.RouteKind.Nobody).Select(r => $"{r.Target.Name}>{(r.Kind == HandoffRouting.RouteKind.Controller ? r.Address!.Callsign : r.Kind.ToString())}"))}; {sectors.Count} listed, same as vatSys's: {sameList}; next {next} -> {chosen?.Target.Name ?? "none"}; line \"{((SectorHandoffView)Shots.Get(typeof(SectorHandoffWindow), ours, "_view")!).Hint.Text}\"; vatSys's open: {theirs}");
        // vatSys's scope takes the focus on every mouse move over it, unless something holds the mouse.
        var held = !Shots.Host.CanFocus;
        if (!held)
        {
            Shots.Host.Activate();
            Shots.Host.Focus();
        }
        await Task.Delay(300);
        Console.WriteLine($"Handoff {name}: holds the mouse: {held}; {(ours.IsDisposed || !ours.Visible ? "CLOSED" : "still open")} after a mouse move over the scope");
        if (ours.IsDisposed || !ours.Visible)
            return;

        Shots.SquareCorners(ours);
        ours.Activate();
        await Task.Delay(300);
        Shots.Save(ours, "handoff-" + name);
        // Escape, as the controller would press it.
        var view = (SectorHandoffView)Shots.Get(typeof(SectorHandoffWindow), ours, "_view")!;
        view.RaiseEvent(new System.Windows.Input.KeyEventArgs(System.Windows.Input.Keyboard.PrimaryDevice,
            System.Windows.PresentationSource.FromVisual(view)!, 0, System.Windows.Input.Key.Escape)
            { RoutedEvent = System.Windows.Input.Keyboard.PreviewKeyDownEvent });
        await Task.Delay(300);
        Console.WriteLine($"Handoff {name}: after Escape: open {ours.Visible}, disposed {ours.IsDisposed}, mouse given back {Shots.Host.CanFocus}");
    }

    // A flight plan tracked by this controller from Benalla, with no radar track, whose route
    // crosses into the sector named in ten minutes.
    static FDP2.FDR Mine(string callsign, string? into)
    {
        var type = typeof(FDP2.FDR);
        var fdr = (FDP2.FDR)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(type);
        Shots.Set(type, fdr, "callsign", callsign);
        Shots.Set(type, fdr, "trackingcontroller", new NetworkATC { Callsign = Me });
        Shots.Set(type, fdr, "controllingsector", Sector("BLA"));

        var route = new FDP2.FDR.ExtractedRoute(fdr);
        if (into != null)
        {
            route.Add(new FDP2.FDR.ExtractedRoute.Segment(route)
            {
                Type = FDP2.FDR.ExtractedRoute.Segment.SegmentTypes.ZPOINT,
                Tag = Sector(into).Volumes.First(),
                ETONoEvent = DateTime.UtcNow.AddMinutes(10),
            });
        }
        Shots.Set(type, fdr, "extractedroute", route);

        ((List<FDP2.FDR>)Shots.Get(typeof(FDP2), null, "fdrs")!).Add(fdr);
        return fdr;
    }
}
