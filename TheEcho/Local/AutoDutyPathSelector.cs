using System.Reflection;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using ECommons.Reflection;
using TheEcho.Core.Sync;

namespace TheEcho.Local;

/// <summary>
/// Forces the current AutoDuty profile's PathSelectionsByPath map to the same
/// path file for every job, so all four clients run the identical path.
/// Uses reflection into the AutoDuty plugin instance because AutoDuty's IPC
/// cannot set dictionary config values. The previous value is restored on cleanup.
/// </summary>
public sealed class AutoDutyPathSelector
{
    private readonly IPluginLog log;
    private readonly IDalamudPluginInterface pluginInterface;
    private bool applied;
    private object? selections;
    private PropertyInfo? indexer;
    private MethodInfo? remove;
    private object? previousValue;
    private bool hadPrevious;
    private uint appliedTerritory;
    private string appliedPathFileName = string.Empty;

    public AutoDutyPathSelector(IPluginLog log, IDalamudPluginInterface pluginInterface)
    {
        this.log = log ?? throw new ArgumentNullException(nameof(log));
        this.pluginInterface = pluginInterface ?? throw new ArgumentNullException(nameof(pluginInterface));
    }

    public bool EnsurePathFile(string pathFileName, string pathFileBase64, out string? error)
    {
        string pathsDirectory = AutoDutyConfigInspector.GetPathsDirectory(
            this.pluginInterface.GetPluginConfigDirectory());
        if (!AutoDutyConfigInspector.EnsurePathFile(pathsDirectory, pathFileName, pathFileBase64, out error))
        {
            this.log.Warning(error ?? "AutoDuty path file validation failed");
            return false;
        }

        this.log.Debug($"Ensured AutoDuty path file on this client: {pathFileName}");
        return true;
    }

    public bool Apply(uint territoryType, string pathFileName, out string? error)
    {
        error = null;
        if (this.applied)
        {
            if (this.appliedTerritory == territoryType && string.Equals(this.appliedPathFileName, pathFileName, StringComparison.OrdinalIgnoreCase))
                return true;
            this.Restore();
        }

        try
        {
            string pathOnDisk = Path.Combine(
                AutoDutyConfigInspector.GetPathsDirectory(this.pluginInterface.GetPluginConfigDirectory()),
                pathFileName);
            if (!File.Exists(pathOnDisk))
            {
                error = $"AutoDuty path file not found on this client: {pathFileName}";
                return false;
            }

            if (!DalamudReflector.TryGetDalamudPlugin("AutoDuty", out object plugin, suppressErrors: true, ignoreCache: true))
            {
                error = "AutoDuty path selection override failed: AutoDuty plugin instance not available";
                return false;
            }

            Assembly assembly = plugin.GetType().Assembly;
            Type configMainType = assembly.GetType("AutoDuty.Configurations.ConfigurationMain")
                                  ?? throw new MissingMemberException("AutoDuty.ConfigurationMain not found");
            PropertyInfo instanceProperty = configMainType.GetProperty("Instance", BindingFlags.Public | BindingFlags.Static)
                                            ?? throw new MissingMemberException("ConfigurationMain.Instance not found");
            object configMain = instanceProperty.GetValue(null)
                                ?? throw new InvalidOperationException("ConfigurationMain.Instance is null");
            PropertyInfo currentConfigProperty = configMainType.GetProperty("GetCurrentConfig", BindingFlags.Public | BindingFlags.Instance)
                                                  ?? throw new MissingMemberException("ConfigurationMain.GetCurrentConfig not found");
            object profile = currentConfigProperty.GetValue(configMain)
                             ?? throw new InvalidOperationException("AutoDuty current config is null");
            object meta = profile.GetType().GetProperty("Meta", BindingFlags.Public | BindingFlags.Instance)?.GetValue(profile)
                          ?? throw new MissingMemberException("ConfigurationProfileV2.Meta not found");
            PropertyInfo selectionsProperty = meta.GetType().GetProperty("PathSelectionsByPath", BindingFlags.Public | BindingFlags.Instance)
                                              ?? throw new MissingMemberException("Meta.PathSelectionsByPath not found");
            object selectionsObject = selectionsProperty.GetValue(meta)
                                      ?? throw new InvalidOperationException("PathSelectionsByPath is null");

            Type mapType = selectionsProperty.PropertyType;
            Type valueType = mapType.GetGenericArguments()[1];
            Type jobWithRoleType = valueType.GetGenericArguments()[1];
            object allJobs = Enum.Parse(jobWithRoleType, "All");
            object inner = Activator.CreateInstance(valueType)
                           ?? throw new InvalidOperationException("Failed to create path selection value");
            MethodInfo add = valueType.GetMethod("Add", [typeof(string), jobWithRoleType])
                             ?? throw new MissingMemberException("Path selection dictionary Add not found");
            add.Invoke(inner, [pathFileName, allJobs]);

            MethodInfo? tryGet = mapType.GetMethod("TryGetValue");
            object?[] getArgs = [territoryType, null];
            bool had = tryGet is not null && (bool)(tryGet.Invoke(selectionsObject, getArgs) ?? false);
            PropertyInfo indexerProperty = mapType.GetProperty("Item")
                                           ?? throw new MissingMemberException("Path selection dictionary indexer not found");
            MethodInfo? removeMethod = mapType.GetMethod("Remove", [typeof(uint)]);

            this.selections = selectionsObject;
            this.indexer = indexerProperty;
            this.remove = removeMethod;
            this.previousValue = getArgs[1];
            this.hadPrevious = had;
            this.appliedTerritory = territoryType;
            this.appliedPathFileName = pathFileName;

            indexerProperty.SetValue(selectionsObject, inner, [territoryType]);
            this.applied = true;
            this.log.Debug($"Forced AutoDuty path selection for territory {territoryType}: {pathFileName}");
            return true;
        }
        catch (Exception ex)
        {
            error = $"AutoDuty path selection override failed: {ex.Message}";
            this.log.Warning(error ?? "AutoDuty path file validation failed");
            return false;
        }
    }

    public void Restore()
    {
        if (!this.applied)
            return;

        try
        {
            if (this.selections is not null && this.indexer is not null)
            {
                if (this.hadPrevious)
                {
                    this.indexer.SetValue(this.selections, this.previousValue, [this.appliedTerritory]);
                }
                else if (this.remove is not null)
                {
                    this.remove.Invoke(this.selections, [this.appliedTerritory]);
                }
            }

            this.log.Debug($"Restored AutoDuty path selection for territory {this.appliedTerritory}");
        }
        catch (Exception ex)
        {
            this.log.Debug($"Restore path selection failed: {ex.Message}");
        }
        finally
        {
            this.applied = false;
            this.selections = null;
            this.indexer = null;
            this.remove = null;
            this.previousValue = null;
            this.hadPrevious = false;
            this.appliedPathFileName = string.Empty;
        }
    }
}
