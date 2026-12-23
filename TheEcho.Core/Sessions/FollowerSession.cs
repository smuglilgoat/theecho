using TheEcho.Core.Sync;

namespace TheEcho.Core.Sessions;

public enum FollowerAction
{
    Prepare,
    FormParty,
    AcceptQueue,
    StartNavigation,
    Stop,
    Repair,
}

public interface IFollowerHost
{
    Task SendToLeaderAsync(Message message, CancellationToken cancellationToken = default);

    Task OnActionAsync(
        FollowerAction action,
        SessionConfig? config,
        Command? command,
        CancellationToken cancellationToken = default);
}

public sealed class FollowerSession
{
    private readonly PeerInfo self;
    private readonly IFollowerHost host;
    private readonly Dictionary<string, AckPayload> processedCommands = new();

    public FollowerSession(PeerInfo self, IFollowerHost host)
    {
        if (string.IsNullOrWhiteSpace(self.ContentId))
            throw new ArgumentException("Self ContentId is required.", nameof(self));

        this.self = self;
        this.host = host ?? throw new ArgumentNullException(nameof(host));
    }

    public LocalPhase Phase { get; private set; } = LocalPhase.Disconnected;
    public string? SessionId { get; private set; }
    public SessionConfig? Config { get; private set; }
    public StateReport? LatestReport { get; private set; }
    public PeerInfo? LeaderPeer { get; private set; }

    public Message CreateHello() => new()
    {
        Kind = MessageKind.Hello,
        SenderCid = this.self.ContentId,
        SessionId = this.SessionId,
        Peer = this.self,
    };

    public async Task ArmAsync(StateReport? report = null, CancellationToken cancellationToken = default)
    {
        if (this.Phase is not (LocalPhase.Connected or LocalPhase.Stopped))
            throw new InvalidOperationException($"Cannot arm from phase {this.Phase}.");

        report ??= new StateReport { Phase = LocalPhase.Armed };
        report.Phase = LocalPhase.Armed;
        await this.ReportStateAsync(report, cancellationToken).ConfigureAwait(false);
    }

    public async Task ReceiveAsync(Message message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);

        switch (message.Kind)
        {
            case MessageKind.Welcome:
                this.ReceiveWelcome(message);
                break;
            case MessageKind.SessionConfig:
                await this.ReceiveConfigAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            case MessageKind.Command:
                await this.ReceiveCommandAsync(message, cancellationToken).ConfigureAwait(false);
                break;
            case MessageKind.Ping:
                await this.host.SendToLeaderAsync(new Message
                {
                    Kind = MessageKind.Pong,
                    SenderCid = this.self.ContentId,
                    SessionId = this.SessionId,
                }, cancellationToken).ConfigureAwait(false);
                break;
        }
    }

    public async Task ReportStateAsync(StateReport report, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(report);
        this.Phase = report.Phase;
        this.LatestReport = report;
        await this.host.SendToLeaderAsync(new Message
        {
            Kind = MessageKind.StateReport,
            SenderCid = this.self.ContentId,
            SessionId = this.SessionId,
            State = report,
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task ReportPreflightResultAsync(
        bool success,
        string? error = null,
        IReadOnlyList<PreflightCheck>? checks = null,
        CancellationToken cancellationToken = default) =>
        this.ReportStateAsync(new StateReport
        {
            Phase = success ? LocalPhase.Ready : LocalPhase.Faulted,
            Error = success ? null : error ?? "preflight failed",
            AutoDutyStopped = true,
            PreflightChecks = checks is null ? [] : [.. checks],
        }, cancellationToken);

    private void ReceiveWelcome(Message message)
    {
        if (this.Phase is not (LocalPhase.Disconnected or LocalPhase.Faulted))
            return;

        if (string.IsNullOrEmpty(message.Error) && message.Peer is not null)
            this.LeaderPeer = message.Peer;

        this.Phase = string.IsNullOrEmpty(message.Error) ? LocalPhase.Connected : LocalPhase.Faulted;
        if (!string.IsNullOrEmpty(message.Error))
        {
            this.LatestReport = new StateReport { Phase = LocalPhase.Faulted, Error = message.Error };
        }
        else
        {
            this.LatestReport = new StateReport { Phase = LocalPhase.Connected };
        }
    }

    private async Task ReceiveConfigAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.Config is null || string.IsNullOrEmpty(message.SessionId))
        {
            await this.SendAckAsync(message.CommandId, message.SessionId, false, "invalid session config", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (this.SessionId == message.SessionId && this.Config is not null)
        {
            await this.SendAckAsync(message.CommandId, message.SessionId, true, null, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (this.Phase is LocalPhase.Disconnected or LocalPhase.Faulted)
        {
            await this.SendAckAsync(message.CommandId, message.SessionId, false, "not connected", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (this.Phase is LocalPhase.Preparing or LocalPhase.Ready)
        {
            await this.SendAckAsync(message.CommandId, message.SessionId, false, "session already configured", cancellationToken).ConfigureAwait(false);
            return;
        }

        this.SessionId = message.SessionId;
        this.Config = message.Config;
        this.processedCommands.Clear();
        this.Phase = LocalPhase.Preparing;
        this.LatestReport = new StateReport { Phase = LocalPhase.Preparing };
        await this.SendAckAsync(message.CommandId, message.SessionId, true, null, cancellationToken).ConfigureAwait(false);
        await this.host.OnActionAsync(FollowerAction.Prepare, this.Config, null, cancellationToken).ConfigureAwait(false);
    }

    private async Task ReceiveCommandAsync(Message message, CancellationToken cancellationToken)
    {
        if (message.Command is null || string.IsNullOrEmpty(message.CommandId))
        {
            await this.SendAckAsync(message.CommandId, message.SessionId, false, "invalid command", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (string.IsNullOrEmpty(this.SessionId) || message.SessionId != this.SessionId)
        {
            await this.SendAckAsync(message.CommandId, message.SessionId, false, "stale session", cancellationToken).ConfigureAwait(false);
            return;
        }

        if (this.processedCommands.TryGetValue(message.CommandId, out AckPayload? prior))
        {
            await this.SendAckAsync(message.CommandId, this.SessionId, prior.Success, prior.Detail, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (!Enum.IsDefined(message.Command.Type))
        {
            await this.SendAckAsync(message.CommandId, this.SessionId, false, "unknown command", cancellationToken).ConfigureAwait(false);
            return;
        }

        FollowerAction action = message.Command.Type switch
        {
            CommandType.FormParty => FollowerAction.FormParty,
            CommandType.AcceptQueue => FollowerAction.AcceptQueue,
            CommandType.StartNavigation => FollowerAction.StartNavigation,
            CommandType.Stop => FollowerAction.Stop,
            CommandType.Repair => FollowerAction.Repair,
            _ => throw new ArgumentOutOfRangeException(nameof(message), message.Command.Type, "Unknown command type."),
        };

        switch (message.Command.Type)
        {
            case CommandType.AcceptQueue:
                this.Phase = LocalPhase.Queuing;
                break;
            case CommandType.StartNavigation:
                this.Phase = LocalPhase.StartingNavigation;
                break;
            case CommandType.Stop:
                this.Phase = LocalPhase.Stopping;
                break;
            case CommandType.Repair:
                this.Phase = LocalPhase.Repairing;
                break;
        }

        var ack = new AckPayload { Success = true };
        this.processedCommands[message.CommandId] = ack;
        await this.SendAckAsync(message.CommandId, this.SessionId, true, null, cancellationToken).ConfigureAwait(false);
        await this.host.OnActionAsync(action, this.Config, message.Command, cancellationToken).ConfigureAwait(false);
    }

    private Task SendAckAsync(
        string? commandId,
        string? sessionId,
        bool success,
        string? detail,
        CancellationToken cancellationToken) =>
        this.host.SendToLeaderAsync(new Message
        {
            Kind = MessageKind.Ack,
            SenderCid = this.self.ContentId,
            SessionId = sessionId,
            CommandId = commandId,
            Ack = new AckPayload { Success = success, Detail = detail },
        }, cancellationToken);
}
