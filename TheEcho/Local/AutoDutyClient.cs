using Dalamud.Plugin;
using Dalamud.Plugin.Ipc;
using Dalamud.Plugin.Ipc.Exceptions;

namespace TheEcho.Local;

/// <summary>
/// Typed wrapper over AutoDuty's local Dalamud IPC. Every method reports whether the
/// provider channel existed and the call completed, instead of conflating a missing
/// plugin with a false return value.
/// </summary>
public sealed class AutoDutyClient
{
    private readonly ICallGateSubscriber<uint, int, bool, object> run;
    private readonly ICallGateSubscriber<bool, object> start;
    private readonly ICallGateSubscriber<object> stop;
    private readonly ICallGateSubscriber<bool> isStopped;
    private readonly ICallGateSubscriber<bool> isNavigating;
    private readonly ICallGateSubscriber<bool> isLooping;
    private readonly ICallGateSubscriber<uint, bool> contentHasPath;
    private readonly ICallGateSubscriber<int, object> setLevelingMode;
    private readonly ICallGateSubscriber<object, bool> pushConfigOverrides;
    private readonly ICallGateSubscriber<bool> popConfigOverrides;
    private readonly ICallGateSubscriber<string, string> getConfig;

    public AutoDutyClient(IDalamudPluginInterface pluginInterface)
    {
        ArgumentNullException.ThrowIfNull(pluginInterface);
        this.run = pluginInterface.GetIpcSubscriber<uint, int, bool, object>("AutoDuty.Run");
        this.start = pluginInterface.GetIpcSubscriber<bool, object>("AutoDuty.Start");
        this.stop = pluginInterface.GetIpcSubscriber<object>("AutoDuty.Stop");
        this.isStopped = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.IsStopped");
        this.isNavigating = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.IsNavigating");
        this.isLooping = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.IsLooping");
        this.contentHasPath = pluginInterface.GetIpcSubscriber<uint, bool>("AutoDuty.ContentHasPath");
        this.setLevelingMode = pluginInterface.GetIpcSubscriber<int, object>("AutoDuty.SetLevelingMode");
        this.pushConfigOverrides = pluginInterface.GetIpcSubscriber<object, bool>("AutoDuty.PushConfigOverrides");
        this.popConfigOverrides = pluginInterface.GetIpcSubscriber<bool>("AutoDuty.PopConfigOverrides");
        this.getConfig = pluginInterface.GetIpcSubscriber<string, string>("AutoDuty.GetConfig");
    }

    public bool IsAvailable(out string? missingChannel)
    {
        foreach ((string name, ICallGateSubscriber gate, bool isFunction) in this.Channels())
        {
            try
            {
                if (isFunction ? gate.HasFunction : gate.HasAction)
                    continue;
            }
            catch (Exception ex)
            {
                missingChannel = $"{name} ({ex.Message})";
                return false;
            }

            missingChannel = name;
            return false;
        }

        missingChannel = null;
        return true;
    }

    public IpcCallResult Run(uint territoryType, int loops, bool bareMode) =>
        InvokeAction("AutoDuty.Run", this.run, () => this.run.InvokeAction(territoryType, loops, bareMode));

    public IpcCallResult Start(bool startFromZero) =>
        InvokeAction("AutoDuty.Start", this.start, () => this.start.InvokeAction(startFromZero));

    public IpcCallResult Stop() =>
        InvokeAction("AutoDuty.Stop", this.stop, () => this.stop.InvokeAction());

    public IpcValueResult<bool> IsStopped() =>
        InvokeFunc("AutoDuty.IsStopped", this.isStopped, () => this.isStopped.InvokeFunc());

    public IpcValueResult<bool> IsNavigating() =>
        InvokeFunc("AutoDuty.IsNavigating", this.isNavigating, () => this.isNavigating.InvokeFunc());

    public IpcValueResult<bool> IsLooping() =>
        InvokeFunc("AutoDuty.IsLooping", this.isLooping, () => this.isLooping.InvokeFunc());

    public IpcValueResult<bool> ContentHasPath(uint territoryType) =>
        InvokeFunc("AutoDuty.ContentHasPath", this.contentHasPath, () => this.contentHasPath.InvokeFunc(territoryType));

    public IpcCallResult SetLevelingMode(int mode) =>
        InvokeAction("AutoDuty.SetLevelingMode", this.setLevelingMode, () => this.setLevelingMode.InvokeAction(mode));

    public IpcValueResult<bool> PushConfigOverrides(IReadOnlyDictionary<string, string> overrides)
    {
        ArgumentNullException.ThrowIfNull(overrides);
        var payload = (object)new Dictionary<string, string>(overrides);
        return InvokeFunc(
            "AutoDuty.PushConfigOverrides",
            this.pushConfigOverrides,
            () => this.pushConfigOverrides.InvokeFunc(payload));
    }

    public IpcValueResult<bool> PopConfigOverrides() =>
        InvokeFunc("AutoDuty.PopConfigOverrides", this.popConfigOverrides, () => this.popConfigOverrides.InvokeFunc());

    public IpcValueResult<string> GetConfig(string name) =>
        InvokeFunc("AutoDuty.GetConfig", this.getConfig, () => this.getConfig.InvokeFunc(name));

    private IEnumerable<(string Name, ICallGateSubscriber Gate, bool IsFunction)> Channels()
    {
        yield return ("AutoDuty.Run", this.run, false);
        yield return ("AutoDuty.Start", this.start, false);
        yield return ("AutoDuty.Stop", this.stop, false);
        yield return ("AutoDuty.IsStopped", this.isStopped, true);
        yield return ("AutoDuty.IsNavigating", this.isNavigating, true);
        yield return ("AutoDuty.IsLooping", this.isLooping, true);
        yield return ("AutoDuty.ContentHasPath", this.contentHasPath, true);
        yield return ("AutoDuty.SetLevelingMode", this.setLevelingMode, false);
        yield return ("AutoDuty.PushConfigOverrides", this.pushConfigOverrides, true);
        yield return ("AutoDuty.PopConfigOverrides", this.popConfigOverrides, true);
        yield return ("AutoDuty.GetConfig", this.getConfig, true);
    }

    private static IpcCallResult InvokeAction(string channel, ICallGateSubscriber subscriber, Action invoke)
    {
        try
        {
            if (!subscriber.HasAction)
                return IpcCallResult.Failure($"{channel}: provider action unavailable");
            invoke();
            return IpcCallResult.Success;
        }
        catch (IpcNotReadyError ex)
        {
            return IpcCallResult.Failure($"{channel}: {ex.Message}");
        }
        catch (Exception ex)
        {
            return IpcCallResult.Failure($"{channel}: {ex.Message}");
        }
    }

    private static IpcValueResult<T> InvokeFunc<T>(string channel, ICallGateSubscriber subscriber, Func<T> invoke)
    {
        try
        {
            if (!subscriber.HasFunction)
                return IpcValueResult<T>.Failure($"{channel}: provider function unavailable");
            return IpcValueResult<T>.Success(invoke());
        }
        catch (IpcNotReadyError ex)
        {
            return IpcValueResult<T>.Failure($"{channel}: {ex.Message}");
        }
        catch (Exception ex)
        {
            return IpcValueResult<T>.Failure($"{channel}: {ex.Message}");
        }
    }
}
