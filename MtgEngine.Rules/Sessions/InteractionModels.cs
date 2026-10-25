using MtgEngine.Cards;
using MtgEngine.Rules.Engine;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Views;

namespace MtgEngine.Rules.Sessions;

public enum InteractionKind { Priority, Targets, Payment, Attackers, Blockers, Damage, Discard }
public enum OfferedActionKind { Pass, PlayLand, ProduceMana, BeginCast }
public enum CommandRejection { Unauthenticated, UnknownSeat, WrongGame, StaleRequest, WrongActor, InvalidChoice, Finished }

public sealed class CommandRejectedException(CommandRejection reason) : InvalidOperationException("The command is not valid for the current request.")
{
    public CommandRejection Reason { get; } = reason;
}

/// <summary>Host supplies an authenticated principal separately; an envelope cannot claim a seat.</summary>
public sealed record SessionCommand(Guid GameId, long Revision, Guid RequestId, PlayerCommand Command);
public abstract record PlayerCommand;
public sealed record PassPriority : PlayerCommand;
public sealed record PlayLand(ObjectId Card) : PlayerCommand;
public sealed record TapMana(ObjectId Source) : PlayerCommand;
public sealed record UndoMana : PlayerCommand;
public sealed record BeginCast(ObjectId Card) : PlayerCommand;
public sealed record SelectTarget(ObjectId? Object = null, PlayerId? Player = null) : PlayerCommand;
public sealed record PayAndCast(ManaPool Payment) : PlayerCommand;
public sealed record CancelCast : PlayerCommand;
public sealed record DeclareAttackers(ImmutableList<AttackDeclaration> Attacks) : PlayerCommand;
public sealed record DeclareBlockers(ImmutableList<BlockDeclaration> Blocks) : PlayerCommand;
public sealed record AssignDamage(ImmutableList<CombatDamageAssignment> Assignments) : PlayerCommand;
public sealed record DiscardCards(ImmutableList<ObjectId> Cards) : PlayerCommand;
public sealed record SetPriorityPolicy(PriorityPolicy Policy) : PlayerCommand;

/// <summary>Explicit user preference above rules sequencing. Stack responses always stop.</summary>
public sealed record PriorityPolicy(bool FullControl, bool AutoPassEmptyStack,
    ImmutableHashSet<Step> OwnTurnStops, ImmutableHashSet<Step> OpponentTurnStops)
{
    public static PriorityPolicy Manual { get; } = new(true, false, [], []);
}

public sealed record OfferedAction(OfferedActionKind Kind, ObjectId? Object = null);
public sealed record TargetChoices(ImmutableList<ObjectId> Objects, ImmutableList<PlayerId> Players, int Required);
public sealed record ManaSourceChoice(ObjectId Source, ManaPool Produces);
public sealed record PaymentChoices(string Cost, ManaPool Pool, ImmutableList<ManaSourceChoice> Sources, bool CanUndo);
public sealed record CastingView(ObjectId Spell, TargetChoices Targets, PaymentChoices? Payment,
    ObjectId? SelectedObject, PlayerId? SelectedPlayer);
public sealed record BlockChoices(ObjectId Attacker, ImmutableList<ObjectId> Blockers, int MinimumIfBlocked);
public sealed record DamageRecipient(ObjectId Blocker, int MinimumForTrample);
public sealed record DamageChoices(ObjectId Attacker, int Total, ImmutableList<DamageRecipient> Blockers, PlayerId? TrampleRecipient);

/// <summary>Only the authenticated deciding player receives candidates; other seats get no prompt.</summary>
public sealed record InteractionPrompt(InteractionKind Kind)
{
    public ImmutableList<OfferedAction> Actions { get; init; } = [];
    public bool CanUndoMana { get; init; }
    public CastingView? Casting { get; init; }
    public ImmutableList<AttackDeclaration> AttackCandidates { get; init; } = [];
    public ImmutableList<BlockChoices> BlockCandidates { get; init; } = [];
    public ImmutableList<DamageChoices> DamageAssignments { get; init; } = [];
    public ImmutableList<ObjectId> DiscardCandidates { get; init; } = [];
    public int DiscardCount { get; init; }
}

/// <summary>RequestId is viewer-specific and renewed on every accepted submission, including preferences.</summary>
public sealed record SessionView(Guid GameId, long Revision, Guid RequestId, ZoneStateView Game,
    InteractionPrompt? Prompt, PriorityPolicy PriorityPolicy);
