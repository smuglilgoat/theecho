using System.Collections;
using System.Reflection;
using Dalamud.Plugin.Services;
using ECommons.DalamudServices;
using ECommons.Reflection;
using FFXIVClientStructs.FFXIV.Client.Game;
using Lumina.Excel.Sheets;
using TheEcho.Core.Sync;

namespace TheEcho.Local;

public enum RepairBeginOutcome
{
    NotNeeded,
    Started,
    Failed,
}

public sealed record RepairBeginResult(RepairBeginOutcome Outcome, double? LowestPercent, string? Error);

public sealed record RepairPollResult(bool Running, bool Success, double? LowestPercent, string? Error);

/// <summary>
/// Checks equipped gear condition and drives AutoDuty's repair helper for
/// either self-repair or a selected city repair NPC. AutoDuty owns the actual
/// travel and repair addon interaction.
/// </summary>
public sealed class RepairController
{
    private static readonly TimeSpan RepairTimeout = TimeSpan.FromMinutes(10);

    private readonly IPluginLog log;
    private bool active;
    private DateTime startedUtc;
    private int triggerPercent;
    private double? lastPercent;
    private Type? helperBaseType;

    public RepairController(IPluginLog log) => this.log = log ?? throw new ArgumentNullException(nameof(log));

    public bool IsActive => this.active;

    public RepairBeginResult Begin(RepairSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        if (this.active)
            this.Cancel();

        this.lastPercent = ReadLowestGearPercent();
        if (this.lastPercent is null)
            return new RepairBeginResult(RepairBeginOutcome.Failed, null, "could not read equipped gear condition");

        if (this.lastPercent.Value > settings.TriggerPercent)
            return new RepairBeginResult(RepairBeginOutcome.NotNeeded, this.lastPercent, null);

        try
        {
            if (!DalamudReflector.TryGetDalamudPlugin("AutoDuty", out object plugin, suppressErrors: true, ignoreCache: true))
                return new RepairBeginResult(RepairBeginOutcome.Failed, this.lastPercent, "AutoDuty plugin instance not available");
            Assembly assembly = plugin.GetType().Assembly;
            Type configType = assembly.GetType("AutoDuty.Configurations.RepairLoopActionConfig")
                              ?? throw new MissingMemberException("AutoDuty.RepairLoopActionConfig not found");
            Type helperType = assembly.GetType("AutoDuty.Helpers.RepairHelper")
                              ?? throw new MissingMemberException("AutoDuty.RepairHelper not found");
            Type baseType = helperType.BaseType
                            ?? throw new MissingMemberException("AutoDuty.RepairHelper base type not found");

            object config = Activator.CreateInstance(configType)
                            ?? throw new InvalidOperationException("Failed to create RepairLoopActionConfig");
            SetProperty(configType, config, "AutoRepairPct", (uint)settings.TriggerPercent);
            SetProperty(configType, config, "AutoRepairSelf", settings.RepairSelf);

            object? preferredNpc = null;
            if (!settings.RepairSelf && settings.RepairNpcDataId != 0)
            {
                preferredNpc = FindRepairNpc(assembly, settings.RepairNpcDataId)
                               ?? throw new InvalidOperationException(
                                   $"AutoDuty repair NPC not found on this client: {settings.RepairNpcName} ({settings.RepairNpcDataId})");
            }

            SetProperty(configType, config, "PreferredRepairNPC", preferredNpc);

            MethodInfo invoke = baseType
                                    .GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                    .FirstOrDefault(m => m.Name == "Invoke" && !m.IsGenericMethod && m.GetParameters().Length == 1)
                                ?? throw new MissingMemberException("AutoDuty repair helper Invoke(config) not found");
            invoke.Invoke(null, [config]);

            FieldInfo stateField = baseType.GetField("State", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                   ?? throw new MissingMemberException("AutoDuty repair helper State not found");
            object? state = stateField.GetValue(null);
            if (!string.Equals(state?.ToString(), "Running", StringComparison.Ordinal))
                return new RepairBeginResult(
                    RepairBeginOutcome.Failed,
                    this.lastPercent,
                    $"AutoDuty repair helper did not start (state: {state ?? "null"})");

            this.helperBaseType = baseType;
            this.triggerPercent = settings.TriggerPercent;
            this.startedUtc = DateTime.UtcNow;
            this.active = true;
            return new RepairBeginResult(RepairBeginOutcome.Started, this.lastPercent, null);
        }
        catch (Exception ex)
        {
            Exception error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            this.log.Warning($"AutoDuty repair start failed: {error.Message}");
            return new RepairBeginResult(RepairBeginOutcome.Failed, this.lastPercent, $"AutoDuty repair start failed: {error.Message}");
        }
    }

    public RepairPollResult Poll()
    {
        if (!this.active)
            return new RepairPollResult(false, true, this.lastPercent, null);

        if (DateTime.UtcNow - this.startedUtc > RepairTimeout)
        {
            this.Cancel();
            return new RepairPollResult(false, false, this.lastPercent, "AutoDuty repair timed out after 10 minutes");
        }

        try
        {
            if (this.helperBaseType is null)
                throw new MissingMemberException("AutoDuty repair helper state unavailable");
            FieldInfo stateField = this.helperBaseType.GetField("State", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                                   ?? throw new MissingMemberException("AutoDuty repair helper State not found");
            object? state = stateField.GetValue(null);
            if (string.Equals(state?.ToString(), "Running", StringComparison.Ordinal))
                return new RepairPollResult(true, false, this.lastPercent, null);

            this.active = false;
            this.helperBaseType = null;
            this.lastPercent = ReadLowestGearPercent();
            if (this.lastPercent is null)
                return new RepairPollResult(false, false, null, "could not read equipped gear condition after repair");
            if (this.lastPercent.Value <= this.triggerPercent)
                return new RepairPollResult(
                    false,
                    false,
                    this.lastPercent,
                    $"repair finished but lowest gear is still {this.lastPercent.Value:0.#}% (trigger {this.triggerPercent}%)");
            return new RepairPollResult(false, true, this.lastPercent, null);
        }
        catch (Exception ex)
        {
            Exception error = ex is TargetInvocationException { InnerException: { } inner } ? inner : ex;
            this.active = false;
            this.helperBaseType = null;
            return new RepairPollResult(false, false, this.lastPercent, $"AutoDuty repair poll failed: {error.Message}");
        }
    }

    public void Cancel()
    {
        if (!this.active)
            return;

        this.active = false;
        try
        {
            if (this.helperBaseType is not null)
            {
                BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
                object? helper = this.helperBaseType.GetProperty("Instance", flags)?.GetValue(null);
                MethodInfo? stop = this.helperBaseType.GetMethod(
                    "StopIfRunning",
                    BindingFlags.Public | BindingFlags.Instance);
                if (helper is not null && stop is not null)
                    stop.Invoke(helper, null);
            }
        }
        catch (Exception ex)
        {
            this.log.Debug($"Cancelling AutoDuty repair failed: {ex.Message}");
        }
        finally
        {
            this.helperBaseType = null;
        }
    }

    public IReadOnlyList<RepairNpcOption> GetRepairNpcs()
    {
        try
        {
            if (!DalamudReflector.TryGetDalamudPlugin("AutoDuty", out object plugin, suppressErrors: true, ignoreCache: true))
                return [];
            Assembly assembly = plugin.GetType().Assembly;
            if (GetRepairNpcList(assembly) is not IEnumerable list)
                return [];

            var options = new List<RepairNpcOption>();
            foreach (object npc in list)
            {
                Type type = npc.GetType();
                uint dataId = Convert.ToUInt32(type.GetProperty("DataId")?.GetValue(npc) ?? 0u);
                string name = type.GetProperty("Name")?.GetValue(npc)?.ToString() ?? string.Empty;
                uint territory = Convert.ToUInt32(type.GetProperty("TerritoryType")?.GetValue(npc) ?? 0u);
                if (dataId == 0 || string.IsNullOrWhiteSpace(name))
                    continue;
                options.Add(new RepairNpcOption(dataId, name, ResolveTerritoryName(territory)));
            }

            return options
                .OrderBy(o => o.Location, StringComparer.OrdinalIgnoreCase)
                .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex)
        {
            this.log.Debug($"Enumerating AutoDuty repair NPCs failed: {ex.Message}");
            return [];
        }
    }

    private static unsafe double? ReadLowestGearPercent()
    {
        InventoryManager* manager = InventoryManager.Instance();
        if (manager == null)
            return null;
        InventoryContainer* container = manager->GetInventoryContainer(InventoryType.EquippedItems);
        if (container == null || !container->IsLoaded)
            return null;

        uint lowest = uint.MaxValue;
        for (int i = 0; i < 13; i++)
        {
            InventoryItem item = container->Items[i];
            if (item.ItemId == 0)
                continue;
            if (item.Condition < lowest)
                lowest = item.Condition;
        }

        return lowest == uint.MaxValue ? null : lowest / 300.0;
    }

    private static object? FindRepairNpc(Assembly assembly, uint dataId)
    {
        if (GetRepairNpcList(assembly) is not IEnumerable list)
            return null;
        foreach (object npc in list)
        {
            object? value = npc.GetType().GetProperty("DataId")?.GetValue(npc);
            if (value is not null && Convert.ToUInt32(value) == dataId)
                return npc;
        }

        return null;
    }

    private static IEnumerable? GetRepairNpcList(Assembly assembly)
    {
        Type? helper = assembly.GetType("AutoDuty.Helpers.RepairNPCHelper");
        FieldInfo? field = helper?.GetField(
            "RepairNPCs",
            BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
        return field?.GetValue(null) as IEnumerable;
    }

    private static string ResolveTerritoryName(uint territoryType)
    {
        try
        {
            string? name = Svc.Data.GetExcelSheet<TerritoryType>()
                ?.GetRowOrDefault(territoryType)
                ?.PlaceName.ValueNullable?.Name.ToString();
            return string.IsNullOrWhiteSpace(name) ? territoryType.ToString() : name;
        }
        catch
        {
            return territoryType.ToString();
        }
    }

    private static void SetProperty(Type type, object instance, string name, object? value)
    {
        PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
                                ?? throw new MissingMemberException(type.FullName, name);
        property.SetValue(instance, value);
    }
}
