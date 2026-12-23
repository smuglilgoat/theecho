using System.Globalization;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Party;
using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using TheEcho.Core.Sync;

namespace TheEcho.Local;

/// <summary>
/// Captures local game state and builds per-instance preflight reports.
/// All calls must be on the framework thread. It performs read-only probes
/// (plus no AutoDuty mutations).
/// </summary>
public sealed class GameStateReader
{
    public const uint PraetoriumTerritory = 1044;
    public const uint PraetoriumContentFinderCondition = 16;
    public const short PraetoriumLevel = 50;

    private readonly IDalamudPluginInterface pluginInterface;
    private readonly AutoDutyClient autoDuty;
    private readonly DutyTracker dutyTracker;
    private readonly IPluginLog log;

    private readonly ICallGateSubscriber<bool> wrathIpcReady;
    private readonly ICallGateSubscriber<bool> wrathJobReady;
    private readonly ICallGateSubscriber<uint, bool> bossModHasModule;
    private readonly ICallGateSubscriber<bool> vnavmeshReady;

    public GameStateReader(
        IDalamudPluginInterface pluginInterface,
        AutoDutyClient autoDuty,
        DutyTracker dutyTracker,
        IPluginLog log)
    {
        this.pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
        this.autoDuty = autoDuty ?? throw new ArgumentNullException(nameof(autoDuty));
        this.dutyTracker = dutyTracker ?? throw new ArgumentNullException(nameof(dutyTracker));
        this.log = log ?? throw new ArgumentNullException(nameof(log));

        this.wrathIpcReady = pluginInterface.GetIpcSubscriber<bool>("WrathCombo.IPCReady");
        this.wrathJobReady = pluginInterface.GetIpcSubscriber<bool>("WrathCombo.IsCurrentJobAutoRotationReady");
        this.bossModHasModule = pluginInterface.GetIpcSubscriber<uint, bool>("BossMod.HasModuleByDataId");
        this.vnavmeshReady = pluginInterface.GetIpcSubscriber<bool>("vnavmesh.Nav.IsReady");
    }

    public PeerInfo GetPeerInfo()
    {
        bool loaded = Svc.PlayerState.IsLoaded;
        var versions = this.GetPluginVersions();
        versions["TheEcho"] = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "unknown";

        return new PeerInfo
        {
            ProtocolVersion = ProtocolConstants.Version,
            ContentId = loaded ? Svc.PlayerState.ContentId.ToString(CultureInfo.InvariantCulture) : "0",
            Name = loaded ? Svc.PlayerState.CharacterName : string.Empty,
            WorldId = loaded ? (int)Svc.PlayerState.CurrentWorld.RowId : 0,
            WorldName = loaded ? Svc.PlayerState.CurrentWorld.ValueNullable?.Name.ToString() ?? string.Empty : string.Empty,
            PluginVersions = versions,
        };
    }

    public LocalObservation Observe(
        bool includePreflightProbes = false,
        uint dutyTerritory = SessionDefaults.DefaultDutyTerritory)
    {
        bool loggedIn = Svc.ClientState.IsLoggedIn;
        bool playerLoaded = Svc.PlayerState.IsLoaded;
        short level = playerLoaded ? Svc.PlayerState.Level : (short)0;
        uint jobId = playerLoaded ? Svc.PlayerState.ClassJob.RowId : 0;
        uint territory = Svc.ClientState.TerritoryType;

        ICondition condition = Svc.Condition;
        bool boundByDuty = condition[ConditionFlag.BoundByDuty] ||
                           condition[ConditionFlag.BoundByDuty56] ||
                           condition[ConditionFlag.BoundByDuty95] ||
                           territory == PraetoriumTerritory;
        bool betweenAreas = condition[ConditionFlag.BetweenAreas] || condition[ConditionFlag.BetweenAreas51];
        bool inDutyQueue = condition[ConditionFlag.InDutyQueue];
        bool inCutscene = condition[ConditionFlag.WatchingCutscene] ||
                          condition[ConditionFlag.WatchingCutscene78] ||
                          condition[ConditionFlag.OccupiedInCutSceneEvent];
        bool inCombat = condition[ConditionFlag.InCombat];
        bool unconscious = condition[ConditionFlag.Unconscious];
        bool dutyStarted = Svc.DutyState.IsDutyStarted;
        bool dutyCompleted = this.dutyTracker.DutyCompleted;

        (string[] partyCids, string? partyLeaderCid) = this.ReadParty(playerLoaded ? Svc.PlayerState.ContentId : 0);

        bool autoDutyAvailable = this.autoDuty.IsAvailable(out string? missingChannel);
        string? autoDutyError = autoDutyAvailable ? null : $"AutoDuty IPC missing: {missingChannel}";
        bool autoDutyStopped = false;
        bool autoDutyNavigating = false;
        bool autoDutyLooping = false;
        bool autoDutyPathExists = false;
        if (autoDutyAvailable)
        {
            autoDutyError = this.CollectAutoDutyState(
                dutyTerritory,
                ref autoDutyStopped,
                ref autoDutyNavigating,
                ref autoDutyLooping,
                ref autoDutyPathExists);
        }

        bool? dutyUnlocked = null;
        short dutyRequiredLevel = dutyTerritory == PraetoriumTerritory ? PraetoriumLevel : (short)0;
        string? dutyUnlockError = null;
        bool wrathAvailable = false;
        bool wrathIpcReady = false;
        bool wrathJobReady = false;
        string? wrathError = null;
        bool bossModAvailable = false;
        string? bossModProvider = null;
        string? bossModError = null;
        bool vnavmeshAvailable = false;
        bool vnavmeshReadyValue = false;
        string? vnavmeshError = null;
        AutoDutyConfigState autoDutyConfig = new(false, false, AutoDutyConfigInspector.DefaultPipeName, null);
        bool? autoDutyPipePresent = null;

        if (includePreflightProbes)
        {
            (dutyUnlocked, dutyRequiredLevel, dutyUnlockError) = this.ReadDutyUnlocked(dutyTerritory);
            (wrathAvailable, wrathIpcReady, wrathJobReady, wrathError) = this.ReadWrath();
            (bossModAvailable, bossModProvider, bossModError) = this.ReadBossMod();
            (vnavmeshAvailable, vnavmeshReadyValue, vnavmeshError) = this.ReadVnavmesh();
            (autoDutyConfig, autoDutyPipePresent) = this.ReadAutoDutyConfig();
        }

        return new LocalObservation
        {
            Peer = this.GetPeerInfo(),
            IsLoggedIn = loggedIn,
            PlayerLoaded = playerLoaded,
            Level = level,
            JobId = jobId,
            Territory = territory,
            BoundByDuty = boundByDuty,
            BetweenAreas = betweenAreas,
            InDutyQueue = inDutyQueue,
            InCutscene = inCutscene,
            InCombat = inCombat,
            Unconscious = unconscious,
            DutyStarted = dutyStarted,
            DutyCompleted = dutyCompleted,
            PartyMemberCids = partyCids,
            PartyLeaderCid = partyLeaderCid,
            AutoDutyAvailable = autoDutyAvailable,
            AutoDutyError = autoDutyError,
            AutoDutyStopped = autoDutyStopped,
            AutoDutyNavigating = autoDutyNavigating,
            AutoDutyLooping = autoDutyLooping,
            AutoDutyPathExists = autoDutyPathExists,
            DutyUnlocked = dutyUnlocked,
            DutyRequiredLevel = dutyRequiredLevel,
            DutyUnlockError = dutyUnlockError,
            WrathAvailable = wrathAvailable,
            WrathIpcReady = wrathIpcReady,
            WrathJobReady = wrathJobReady,
            WrathError = wrathError,
            BossModAvailable = bossModAvailable,
            BossModProvider = bossModProvider,
            BossModError = bossModError,
            VnavmeshAvailable = vnavmeshAvailable,
            VnavmeshReady = vnavmeshReadyValue,
            VnavmeshError = vnavmeshError,
            AutoDutyConfig = autoDutyConfig,
            AutoDutyPipePresent = autoDutyPipePresent,
            LowestGearPercent = RepairController.ReadLowestGearPercent(),
            PluginVersions = this.GetPluginVersions(),
        };
    }

    public PreflightReport CapturePreflight(
        SessionConfig? config = null,
        string? pathFileName = null,
        uint? dutyTerritory = null)
    {
        uint effectiveTerritory = dutyTerritory ?? config?.DutyTerritory ?? SessionDefaults.DefaultDutyTerritory;
        LocalObservation o = this.Observe(includePreflightProbes: true, effectiveTerritory);
        string effectivePathFile = pathFileName ??
                                   config?.PathFileName ??
                                   this.GetDefaultPathFile(effectiveTerritory);
        var report = new PreflightReport();

        report.Add(
            "character",
            "Character logged in and loaded",
            o.IsLoggedIn && o.PlayerLoaded,
            o.PlayerLoaded ? o.Peer.Name : "not loaded");
        report.Add(
            "world",
            "In world and not in a duty",
            o.InWorld,
            $"territory {o.Territory}" + (o.BetweenAreas ? ", between areas" : string.Empty));
        short requiredLevel = o.DutyRequiredLevel > 0 ? o.DutyRequiredLevel : (short)1;
        report.Add(
            "level",
            $"Level {requiredLevel} or higher",
            o.PlayerLoaded && o.Level >= requiredLevel,
            $"level {o.Level}");
        report.Add(
            "unlock",
            $"Duty unlocked (territory {effectiveTerritory})",
            o.DutyUnlocked == true,
            o.DutyUnlockError ?? (o.DutyUnlocked == true ? null : "instance content not unlocked"));

        report.Add(
            "autoduty",
            "AutoDuty loaded and IPC available",
            o.AutoDutyAvailable,
            o.AutoDutyAvailable ? null : o.AutoDutyError);
        report.Add(
            "autoduty-stopped",
            "AutoDuty is stopped",
            o.AutoDutyAvailable && o.AutoDutyStopped,
            o.AutoDutyAvailable ? (o.AutoDutyStopped ? null : "AutoDuty is still running") : o.AutoDutyError);
        report.Add(
            "autoduty-path",
            $"AutoDuty path loaded ({effectiveTerritory})",
            o.AutoDutyAvailable && o.AutoDutyPathExists,
            o.AutoDutyAvailable ? (o.AutoDutyPathExists ? null : $"territory {effectiveTerritory} path not loaded") : o.AutoDutyError);
        (bool preferredPathPresent, string? preferredPathError) = this.CheckPreferredPathFile(effectivePathFile);
        report.Add(
            "autoduty-path-file",
            $"AutoDuty path file present ({effectivePathFile})",
            preferredPathPresent,
            preferredPathError);
        report.Add(
            "autoduty-config",
            "AutoDuty config readable",
            o.AutoDutyConfig.Error is null,
            o.AutoDutyConfig.Error ?? (o.AutoDutyConfig.FileFound ? null : "config file not found (defaults assumed)"));
        string? multiboxNote = o.AutoDutyPipePresent == true
            ? $"pipe {o.AutoDutyConfig.PipeName} exists; confirm AutoDuty Multiboxing is OFF in its UI"
            : o.AutoDutyConfig.Host
                ? "Host=true is stored in AutoDuty config; confirm AutoDuty Multiboxing is OFF in its UI"
                : null;
        report.Add(
            "autoduty-multibox",
            "AutoDuty multibox is OFF (operator check)",
            true,
            multiboxNote);

        report.Add(
            "vnavmesh",
            "vnavmesh loaded and mesh ready",
            o.VnavmeshAvailable && o.VnavmeshReady,
            o.VnavmeshError ?? (o.VnavmeshReady ? null : "vnavmesh mesh not ready"));
        report.Add(
            "bossmod",
            "BossMod loaded and IPC available",
            o.BossModAvailable,
            o.BossModAvailable ? o.BossModProvider : o.BossModError);
        report.Add(
            "wrathcombo",
            "Wrath Combo loaded and IPC ready",
            o.WrathAvailable && o.WrathIpcReady,
            o.WrathError ?? (o.WrathIpcReady ? null : "WrathCombo.IPCReady is false"));

        bool autoSetupJobs = ReadAutoSetupJobs(config);
        report.Add(
            "wrathcombo-job",
            "Wrath Combo auto-rotation ready for current job",
            o.WrathJobReady || autoSetupJobs,
            o.WrathJobReady
                ? null
                : autoSetupJobs
                    ? "job setup delegated to AutoDuty AutoSetupJobs"
                    : "configure the job in Wrath Combo or enable AutoSetupJobs");

        if (config is not null)
        {
            report.Add(
                "session-config",
                $"Session targets duty {effectiveTerritory}",
                config.DutyTerritory == effectiveTerritory && effectiveTerritory != 0,
                $"duty {config.DutyTerritory}");
        }

        if (!report.Passed)
            this.log.Warning($"Preflight failed: {report.FailureSummary}");

        return report;
    }

    private string? CollectAutoDutyState(
        uint dutyTerritory,
        ref bool stopped,
        ref bool navigating,
        ref bool looping,
        ref bool pathExists)
    {
        string? error = null;

        IpcValueResult<bool> stoppedResult = this.autoDuty.IsStopped();
        if (TryRead(stoppedResult, "IsStopped", ref error, out bool stoppedValue))
            stopped = stoppedValue;

        IpcValueResult<bool> navigatingResult = this.autoDuty.IsNavigating();
        if (TryRead(navigatingResult, "IsNavigating", ref error, out bool navigatingValue))
            navigating = navigatingValue;

        IpcValueResult<bool> loopingResult = this.autoDuty.IsLooping();
        if (TryRead(loopingResult, "IsLooping", ref error, out bool loopingValue))
            looping = loopingValue;

        IpcValueResult<bool> pathResult = this.autoDuty.ContentHasPath(dutyTerritory);
        if (TryRead(pathResult, "ContentHasPath", ref error, out bool pathValue))
            pathExists = pathValue;

        return error;
    }

    private static bool TryRead(IpcValueResult<bool> result, string name, ref string? error, out bool value)
    {
        if (result.Ok)
        {
            value = result.Value;
            return true;
        }

        error ??= result.Error;
        value = false;
        return false;
    }

    public IReadOnlyList<string> GetAvailablePraetoriumPathFiles() =>
        this.GetAvailablePathFiles(SessionDefaults.DefaultDutyTerritory);

    public IReadOnlyList<string> GetAvailablePathFiles(uint dutyTerritory)
    {
        try
        {
            string directory = AutoDutyConfigInspector.GetPathsDirectory(this.pluginInterface.GetPluginConfigDirectory());
            return AutoDutyConfigInspector.ListDutyPathFiles(directory, dutyTerritory);
        }
        catch (Exception ex)
        {
            this.log.Debug($"Enumerating AutoDuty path files failed: {ex.Message}");
            return dutyTerritory == SessionDefaults.DefaultDutyTerritory
                ? [SessionDefaults.PreferredPraetoriumPathFile]
                : [];
        }
    }

    public string GetDefaultPathFile(uint dutyTerritory)
    {
        IReadOnlyList<string> files = this.GetAvailablePathFiles(dutyTerritory);
        if (dutyTerritory == SessionDefaults.DefaultDutyTerritory &&
            files.Contains(SessionDefaults.PreferredPraetoriumPathFile, StringComparer.OrdinalIgnoreCase))
        {
            return SessionDefaults.PreferredPraetoriumPathFile;
        }

        return files.Count > 0 ? files[0] : SessionDefaults.PreferredPraetoriumPathFile;
    }

    public IReadOnlyList<DutyOption> GetAvailableDuties()
    {
        try
        {
            string directory = AutoDutyConfigInspector.GetPathsDirectory(this.pluginInterface.GetPluginConfigDirectory());
            IReadOnlyList<uint> territories = AutoDutyConfigInspector.ListDutyTerritories(directory);
            var options = new List<DutyOption>();
            foreach (uint territory in territories)
                options.Add(new DutyOption(territory, this.ResolveDutyName(territory)));
            return options;
        }
        catch (Exception ex)
        {
            this.log.Debug($"Enumerating AutoDuty duties failed: {ex.Message}");
            return [new DutyOption(SessionDefaults.DefaultDutyTerritory, "The Praetorium")];
        }
    }

    public unsafe int GetItemCount(uint itemId)
    {
        if (itemId == 0)
            return 0;
        try
        {
            InventoryManager* manager = InventoryManager.Instance();
            return manager == null ? 0 : manager->GetInventoryItemCount(itemId);
        }
        catch
        {
            return 0;
        }
    }

    private (bool Present, string? Error) CheckPreferredPathFile(string pathFileName)
    {
        try
        {
            string path = Path.Combine(
                AutoDutyConfigInspector.GetPathsDirectory(this.pluginInterface.GetPluginConfigDirectory()),
                pathFileName);
            return File.Exists(path)
                ? (true, null)
                : (false, $"missing {pathFileName}");
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private (bool? Unlocked, short RequiredLevel, string? Error) ReadDutyUnlocked(uint territoryType) =>
        this.TryResolveDuty(territoryType, out ContentFinderCondition? condition, out InstanceContent? instanceContent, out string? resolveError)
            ? (Svc.UnlockState.IsInstanceContentUnlocked(instanceContent!.Value), condition!.Value.ClassJobLevelRequired, null)
            : (null, 0, resolveError);

    private bool TryResolveDuty(
        uint territoryType,
        out ContentFinderCondition? found,
        out InstanceContent? instanceContent,
        out string? error)
    {
        found = null;
        instanceContent = null;
        error = null;
        try
        {
            ExcelSheet<ContentFinderCondition> sheet = Svc.Data.GetExcelSheet<ContentFinderCondition>();
            foreach (ContentFinderCondition condition in sheet)
            {
                if (!condition.TerritoryType.TryGetValue(out TerritoryType territory) ||
                    territory.RowId != territoryType)
                {
                    continue;
                }

                RowRef contentRef = condition.Content;
                if (!contentRef.TryGetValue<InstanceContent>(out InstanceContent content))
                    continue;
                found = condition;
                instanceContent = content;
                return true;
            }

            error = $"no ContentFinderCondition found for territory {territoryType}";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private string ResolveDutyName(uint territoryType)
    {
        if (this.TryResolveDuty(territoryType, out ContentFinderCondition? condition, out _, out _) &&
            condition is { } row)
        {
            try
            {
                string name = row.Name.ToString();
                if (!string.IsNullOrWhiteSpace(name))
                    return name;
            }
            catch
            {
                // fall through to generic label
            }
        }

        return territoryType == SessionDefaults.DefaultDutyTerritory
            ? "The Praetorium"
            : $"Territory {territoryType}";
    }

    private (bool Available, bool IpcReady, bool JobReady, string? Error) ReadWrath()
    {
        (bool loaded, _) = this.FindLoadedPlugin("WrathCombo");
        if (!loaded)
            return (false, false, false, "WrathCombo plugin not loaded");

        try
        {
            if (!this.wrathIpcReady.HasFunction)
                return (false, false, false, "WrathCombo.IPCReady unavailable");

            bool ipcReady = this.wrathIpcReady.InvokeFunc();
            bool jobReady = false;
            string? jobError = null;
            if (ipcReady)
            {
                if (this.wrathJobReady.HasFunction)
                    jobReady = this.wrathJobReady.InvokeFunc();
                else
                    jobError = "WrathCombo.IsCurrentJobAutoRotationReady unavailable";
            }

            return (true, ipcReady, jobReady, jobError ?? (ipcReady ? null : "WrathCombo IPC not ready"));
        }
        catch (Exception ex)
        {
            return (false, false, false, ex.Message);
        }
    }

    private (bool Available, string? Provider, string? Error) ReadBossMod()
    {
        (bool loaded, _) = this.FindLoadedPlugin("BossMod", "BossModReborn");
        if (!loaded)
            return (false, null, "BossMod / BossModReborn plugin not loaded");

        string? provider = this.FindLoadedPluginName("BossMod", "BossModReborn");
        try
        {
            if (!this.bossModHasModule.HasFunction)
                return (false, provider, "BossMod.HasModuleByDataId IPC unavailable");
            return (true, provider, null);
        }
        catch (Exception ex)
        {
            return (false, provider, ex.Message);
        }
    }

    private (bool Available, bool Ready, string? Error) ReadVnavmesh()
    {
        (bool loaded, _) = this.FindLoadedPlugin("vnavmesh");
        if (!loaded)
            return (false, false, "vnavmesh plugin not loaded");

        try
        {
            if (!this.vnavmeshReady.HasFunction)
                return (false, false, "vnavmesh.Nav.IsReady unavailable");

            bool ready = this.vnavmeshReady.InvokeFunc();
            return (true, ready, null);
        }
        catch (Exception ex)
        {
            return (false, false, ex.Message);
        }
    }

    private (AutoDutyConfigState State, bool? PipePresent) ReadAutoDutyConfig()
    {
        AutoDutyConfigState state;
        try
        {
            string configPath = AutoDutyConfigInspector.GetConfigPath(this.pluginInterface.GetPluginConfigDirectory());
            state = AutoDutyConfigInspector.InspectFile(configPath);
        }
        catch (Exception ex)
        {
            state = new AutoDutyConfigState(false, false, AutoDutyConfigInspector.DefaultPipeName, ex.Message);
        }

        bool? pipePresent = null;
        if (state.FileFound && state.Error is null && OperatingSystem.IsWindows())
            pipePresent = AutoDutyConfigInspector.IsPipePresent(state.PipeName);

        return (state, pipePresent);
    }

    public (string[] Cids, string? LeaderCid) GetPartySnapshot() =>
        this.ReadParty(Svc.PlayerState.IsLoaded ? Svc.PlayerState.ContentId : 0);

    public (string[] Cids, string? LeaderCid) ReadParty(ulong selfContentId)
    {
        try
        {
            IPartyList party = Svc.Party;
            var cids = new List<string>();
            string? leaderCid = null;
            uint leaderIndex = party.PartyLeaderIndex;
            for (int i = 0; i < party.Length; i++)
            {
                IPartyMember? member = party[i];
                if (member is null || member.ContentId == 0)
                    continue;

                string cid = member.ContentId.ToString(CultureInfo.InvariantCulture);
                cids.Add(cid);
                if ((uint)i == leaderIndex)
                    leaderCid = cid;
            }

            if (selfContentId != 0 && party.PartyId != 0)
            {
                string selfCid = selfContentId.ToString(CultureInfo.InvariantCulture);
                if (!cids.Contains(selfCid, StringComparer.Ordinal))
                    cids.Add(selfCid);
            }

            string[] distinct = cids.Distinct(StringComparer.Ordinal).ToArray();
            return (distinct, leaderCid);
        }
        catch (Exception ex)
        {
            this.log.Debug($"ReadParty failed: {ex.Message}");
            return ([], null);
        }
    }

    private (bool Loaded, string? Version) FindLoadedPlugin(params string[] internalNames)
    {
        foreach (IExposedPlugin plugin in this.pluginInterface.InstalledPlugins)
        {
            try
            {
                if (!plugin.IsLoaded)
                    continue;
                if (internalNames.Any(name => string.Equals(name, plugin.InternalName, StringComparison.OrdinalIgnoreCase)))
                    return (true, plugin.Version.ToString());
            }
            catch
            {
                // Ignore one bad plugin entry and continue.
            }
        }

        return (false, null);
    }

    private string? FindLoadedPluginName(params string[] internalNames)
    {
        foreach (IExposedPlugin plugin in this.pluginInterface.InstalledPlugins)
        {
            try
            {
                if (plugin.IsLoaded &&
                    internalNames.Any(name => string.Equals(name, plugin.InternalName, StringComparison.OrdinalIgnoreCase)))
                    return plugin.InternalName;
            }
            catch
            {
                // Ignore one bad plugin entry and continue.
            }
        }

        return null;
    }

    private Dictionary<string, string> GetPluginVersions()
    {
        var versions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (IExposedPlugin plugin in this.pluginInterface.InstalledPlugins)
        {
            try
            {
                if (!plugin.IsLoaded)
                    continue;
                versions[plugin.InternalName] = plugin.Version.ToString();
            }
            catch
            {
                // Best effort only.
            }
        }

        return versions;
    }

    private static bool ReadAutoSetupJobs(SessionConfig? config)
    {
        Dictionary<string, string> defaults = SessionDefaults.AutoDutyOverrides();
        string? value = defaults.GetValueOrDefault("DutyConfig.Wrath.AutoSetupJobs");
        if (config is not null && config.AutoDutyOverrides.TryGetValue("DutyConfig.Wrath.AutoSetupJobs", out string? configured))
            value = configured;
        return bool.TryParse(value, out bool enabled) && enabled;
    }
}
