using System.Globalization;
using Dalamud.Plugin.Services;
using ECommons;
using ECommons.Automation;
using ECommons.DalamudServices;
using ECommons.UIHelpers.AddonMasterImplementations;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using TheEcho.Core.Sync;

namespace TheEcho.Local;

public enum InviteAcceptResult
{
    NoPrompt,
    AcceptedLeaderInvite,
    RejectedOtherInvite,
    LeaderUnknown,
}

/// <summary>
/// Small, verified addon interactions. All methods must be called on the
/// framework thread.
/// </summary>
public sealed class AddonActions
{
    private readonly IPluginLog log;

    public AddonActions(IPluginLog log) => this.log = log ?? throw new ArgumentNullException(nameof(log));

    public bool TryAcceptDutyPop()
    {
        if (!GenericHelpers.TryGetAddonMaster<AddonMaster.ContentsFinderConfirm>(out AddonMaster.ContentsFinderConfirm confirm) ||
            !confirm.IsAddonReady)
        {
            return false;
        }

        confirm.Commence();
        return true;
    }

    public unsafe InviteAcceptResult TryAcceptPartyInvite(PeerInfo? leader)
    {
        if (leader is null)
            return InviteAcceptResult.LeaderUnknown;

        if (!GenericHelpers.TryGetAddonMaster<AddonMaster.SelectYesno>(out AddonMaster.SelectYesno yesno) ||
            !yesno.IsAddonReady)
        {
            return InviteAcceptResult.NoPrompt;
        }

        InfoProxyPartyInvite* invite = InfoProxyPartyInvite.Instance();
        if (invite == null)
            return InviteAcceptResult.NoPrompt;

        string inviterName = invite->InviterName.ToString().Trim();
        ushort inviterWorld = invite->InviterWorldId;
        if (string.IsNullOrWhiteSpace(inviterName) && inviterWorld == 0)
            return InviteAcceptResult.NoPrompt; // unrelated Yes/No prompt

        string promptText = yesno.Text ?? string.Empty;
        if (inviterName.Length == 0 ||
            !promptText.Contains(inviterName, StringComparison.OrdinalIgnoreCase))
        {
            return InviteAcceptResult.NoPrompt; // stale inviter data or an unrelated prompt
        }

        bool fromLeader = inviterWorld == leader.WorldId &&
                          string.Equals(inviterName, leader.Name.Trim(), StringComparison.OrdinalIgnoreCase);
        if (fromLeader)
        {
            yesno.Yes();
            this.log.Debug($"Accepted party invite from leader {leader.Name}.");
            return InviteAcceptResult.AcceptedLeaderInvite;
        }

        yesno.No();
        this.log.Debug($"Declined party invite from unexpected inviter {inviterName} (world {inviterWorld}).");
        return InviteAcceptResult.RejectedOtherInvite;
    }

    public bool TryLeaveParty()
    {
        if (Svc.Party.PartyId == 0 && Svc.Party.Length <= 1)
            return false;

        Chat.ExecuteCommand("/leave");
        this.log.Debug("Requested /leave to clean unexpected party.");
        return true;
    }

    public unsafe bool TryInviteToParty(PeerInfo target)
    {
        if (!ulong.TryParse(target.ContentId, NumberStyles.None, CultureInfo.InvariantCulture, out ulong contentId) || contentId == 0)
            return false;

        InfoProxyPartyInvite* invite = InfoProxyPartyInvite.Instance();
        if (invite == null)
            return false;

        try
        {
            bool sameWorld = target.WorldId == (int)Svc.PlayerState.CurrentWorld.RowId;
            bool sent = sameWorld
                ? invite->InviteToParty(contentId, target.Name, (ushort)target.WorldId)
                : invite->InviteToPartyContentId(contentId, 0);
            if (sent)
                this.log.Debug(
                    sameWorld
                        ? $"Invited {target.Name} ({target.ContentId}) in same world."
                        : $"Invited cross-world {target.Name}@{target.WorldId} ({target.ContentId}).");
            return sent;
        }
        catch (Exception ex)
        {
            this.log.Debug($"Party invite failed for {target.Name}: {ex.Message}");
            return false;
        }
    }

    public bool RequestLeaveDutyFallback()
    {
        Chat.ExecuteCommand("/ad exitduty");
        this.log.Debug("Requested /ad exitduty fallback.");
        return true;
    }
}
