using System.Security.Claims;
using MtgEngine.Cards;
using MtgEngine.Rules.Engine;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Views;
using MtgEngine.Rules.Zones;

namespace MtgEngine.Rules.Sessions;

/// <summary>
/// In-memory authoritative host for the registered rules subset. The transport authenticates
/// principals; this class binds their stable NameIdentifier to seats and consumes requests
/// under a per-session lock. Never accept a serialized ClaimsPrincipal from a client.
/// </summary>
public sealed partial class PlayerSession
{
    private readonly object _gate = new();
    private readonly BasicActions _actions;
    private readonly BasicCombat _combat;
    private readonly ImmutableDictionary<string, PlayerId> _seats;
    private Frame _frame;
    private long _revision;
    private ImmutableDictionary<PlayerId, Guid> _requests;

    private sealed record CastDraft(PlayerId Actor, GameState Proposed, ObjectId Spell, InteractionKind Stage)
    {
        public ImmutableStack<GameState> Undo { get; init; } = ImmutableStack<GameState>.Empty;
    }

    private sealed record Frame(TurnExecution Execution, ImmutableDictionary<PlayerId, PriorityPolicy> Policies)
    {
        public CastDraft? Cast { get; init; }
        public ImmutableStack<TurnExecution> ManaUndo { get; init; } = ImmutableStack<TurnExecution>.Empty;
    }

    public PlayerSession(GameState setup, PlayerId startingPlayer, IEnumerable<BasicCard> cards,
        IReadOnlyDictionary<string, PlayerId> authenticatedSeats)
    {
        ArgumentNullException.ThrowIfNull(authenticatedSeats);
        setup.Validate();
        _seats = authenticatedSeats.ToImmutableDictionary(StringComparer.Ordinal);
        if (_seats.Count != setup.Players.Count || _seats.Keys.Any(string.IsNullOrWhiteSpace)
            || !_seats.Values.ToHashSet().SetEquals(setup.Players.Select(p => p.Id)))
            throw new ArgumentException("Bind each seat to exactly one authenticated subject.", nameof(authenticatedSeats));
        // State snapshots are immutable except for printed-model IReadOnlyList inputs.
        setup = setup with
        {
            Objects = setup.Objects.ToImmutableDictionary(pair => pair.Key, pair => pair.Value with
            {
                Definition = pair.Value.Definition with
                {
                    Faces = pair.Value.Definition.Faces.Select(face => face with
                    {
                        Types = face.Types with { Subtypes = face.Types.SubtypeList.ToImmutableList() },
                    }).ToImmutableList(),
                },
            }),
        };
        _actions = new(cards);
        _actions.ValidateWorld(setup);
        _combat = new(_actions);
        GameId = Guid.NewGuid();
        _frame = Normalize(new(TurnExecution.Start(setup, startingPlayer),
            setup.Players.ToImmutableDictionary(p => p.Id, _ => PriorityPolicy.Manual)));
        _requests = NewRequests();
    }

    public Guid GameId { get; }

    public SessionView View(ClaimsPrincipal authenticatedPrincipal)
    {
        lock (_gate)
            return Project(Actor(authenticatedPrincipal));
    }

    public SessionView Submit(ClaimsPrincipal authenticatedPrincipal, SessionCommand submission)
    {
        ArgumentNullException.ThrowIfNull(submission);
        lock (_gate)
        {
            var actor = Actor(authenticatedPrincipal);
            if (submission.GameId != GameId)
                throw Reject(CommandRejection.WrongGame);
            if (submission.Revision != _revision || submission.RequestId != _requests[actor])
                throw Reject(CommandRejection.StaleRequest);
            if (_frame.Execution.Boundary == ExecutionBoundary.Finished)
                throw Reject(CommandRejection.Finished);
            if (submission.Command is not SetPriorityPolicy && Decision(_frame) != actor)
                throw Reject(CommandRejection.WrongActor);
            var nextRevision = checked(_revision + 1);
            Frame next;
            try
            {
                next = Normalize(Apply(_frame, actor, submission.Command));
            }
            catch (CommandRejectedException) { throw; }
            catch (InvalidOperationException) { throw Reject(CommandRejection.InvalidChoice); }
            catch (ArgumentException) { throw Reject(CommandRejection.InvalidChoice); }
            // Nothing, including a partially completed automatic resolution, is published on failure.
            var requests = NewRequests();
            var response = Project(next, actor, nextRevision, requests[actor]);
            _frame = next;
            _revision = nextRevision;
            _requests = requests;
            return response;
        }
    }

    private Frame Apply(Frame frame, PlayerId actor, PlayerCommand command)
    {
        if (command is SetPriorityPolicy configure)
        {
            ValidatePolicy(configure.Policy);
            return frame with { Policies = frame.Policies.SetItem(actor, configure.Policy) };
        }
        if (frame.Cast is { } cast)
            return ApplyCasting(frame, cast, actor, command);
        var execution = frame.Execution;
        switch (command)
        {
            case PassPriority:
                return ClearUndo(frame with { Execution = execution.Pass(actor) });
            case PlayLand land:
                return ClearUndo(frame with { Execution = _actions.PlayLand(execution, actor, land.Card) });
            case TapMana mana:
                return frame with
                {
                    Execution = _actions.ActivateMana(execution, actor, mana.Source),
                    ManaUndo = frame.ManaUndo.Push(execution),
                };
            case UndoMana:
                execution.RequirePriority(actor);
                if (frame.ManaUndo.IsEmpty)
                    throw Reject(CommandRejection.InvalidChoice);
                return frame with { Execution = frame.ManaUndo.Peek(), ManaUndo = frame.ManaUndo.Pop() };
            case BeginCast begin:
                if (!PriorityActions(execution, actor).Contains(new OfferedAction(OfferedActionKind.BeginCast, begin.Card)))
                    throw Reject(CommandRejection.InvalidChoice);
                var proposed = _actions.ProposeCast(execution, actor, begin.Card, out var spell);
                var stage = _actions.Support(proposed.Objects[spell]).Behavior == BasicBehavior.Creature
                    ? InteractionKind.Payment : InteractionKind.Targets;
                return ClearUndo(frame with { Cast = new(actor, proposed, spell, stage) });
            case DeclareAttackers attackers:
                if (attackers.Attacks is null || attackers.Attacks.Any(a => a is null))
                    throw Reject(CommandRejection.InvalidChoice);
                return ClearUndo(frame with { Execution = _combat.DeclareAttackers(execution, actor, attackers.Attacks) });
            case DeclareBlockers blockers:
                if (blockers.Blocks is null || blockers.Blocks.Any(b => b is null))
                    throw Reject(CommandRejection.InvalidChoice);
                return ClearUndo(frame with { Execution = _combat.DeclareBlockers(execution, actor, blockers.Blocks) });
            case AssignDamage damage:
                if (damage.Assignments is null || damage.Assignments.Any(a => a is null || a.DamageToBlockers is null))
                    throw Reject(CommandRejection.InvalidChoice);
                return ClearUndo(frame with { Execution = _combat.DealDamage(execution, actor, damage.Assignments) });
            case DiscardCards discard:
                if (execution.Boundary != ExecutionBoundary.TurnAction || execution.State.Turn.Step != Step.Cleanup)
                    throw Reject(CommandRejection.InvalidChoice);
                return ClearUndo(frame with { Execution = Discard(execution, actor, discard.Cards) });
            default:
                throw Reject(CommandRejection.InvalidChoice);
        }
    }

    private Frame ApplyCasting(Frame frame, CastDraft cast, PlayerId actor, PlayerCommand command)
    {
        switch (command)
        {
            case CancelCast:
                return frame with { Execution = frame.Execution.RetainAllocations(cast.Proposed), Cast = null };
            case SelectTarget target when cast.Stage == InteractionKind.Targets:
                return frame with
                {
                    Cast = cast with
                    {
                        Proposed = _actions.SelectCastTarget(cast.Proposed, cast.Spell, target.Object, target.Player),
                        Stage = InteractionKind.Payment,
                    },
                };
            case TapMana mana when cast.Stage == InteractionKind.Payment:
                return frame with
                {
                    Cast = cast with { Proposed = _actions.Produce(cast.Proposed, actor, mana.Source), Undo = cast.Undo.Push(cast.Proposed) },
                };
            case UndoMana when cast.Stage == InteractionKind.Payment && !cast.Undo.IsEmpty:
                return frame with { Cast = cast with { Proposed = cast.Undo.Peek(), Undo = cast.Undo.Pop() } };
            case PayAndCast payment when cast.Stage == InteractionKind.Payment:
                ArgumentNullException.ThrowIfNull(payment.Payment);
                return frame with
                {
                    Execution = _actions.PayCast(frame.Execution, actor, cast.Proposed, cast.Spell, payment.Payment),
                    Cast = null,
                };
            default:
                throw Reject(CommandRejection.InvalidChoice);
        }
    }

    private Frame Normalize(Frame frame)
    {
        if (frame.Cast is not null)
            return frame;
        for (var count = 0; count < 512; count++)
        {
            var execution = frame.Execution;
            switch (execution.Boundary)
            {
                case ExecutionBoundary.Checkpoint:
                    frame = frame with { Execution = _combat.CompleteCheckpoint(execution) };
                    break;
                case ExecutionBoundary.Resolution:
                    frame = ClearUndo(frame with { Execution = _actions.Resolve(execution) });
                    break;
                case ExecutionBoundary.TurnAction when execution.State.Turn.Step is Step.Untap or Step.Draw:
                    frame = ClearUndo(frame with { Execution = execution.CompleteBasicTurnAction() });
                    break;
                case ExecutionBoundary.TurnAction when execution.State.Turn.Step == Step.Cleanup
                    && DiscardCount(execution.State) == 0:
                    frame = ClearUndo(frame with { Execution = execution.CompleteBasicTurnAction() });
                    break;
                case ExecutionBoundary.Priority when ShouldYield(frame):
                    frame = ClearUndo(frame with { Execution = execution.Pass(execution.State.Priority.Holder!.Value) });
                    break;
                default:
                    return frame;
            }
        }
        throw new InvalidOperationException("Automatic progression exceeded the supported boundary.");
    }

    private static bool ShouldYield(Frame frame)
    {
        var state = frame.Execution.State;
        var actor = state.Priority.Holder!.Value;
        var policy = frame.Policies[actor];
        return !policy.FullControl && policy.AutoPassEmptyStack && frame.ManaUndo.IsEmpty
            && state.In(ZoneKey.Shared(Zone.Stack)).IsEmpty
            && !(state.Turn.ActivePlayer == actor ? policy.OwnTurnStops : policy.OpponentTurnStops).Contains(state.Turn.Step);
    }

    private static void ValidatePolicy(PriorityPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(policy.OwnTurnStops);
        ArgumentNullException.ThrowIfNull(policy.OpponentTurnStops);
        if (policy.OwnTurnStops.Concat(policy.OpponentTurnStops).Any(step => !Enum.IsDefined(step) || step == Step.Main))
            throw Reject(CommandRejection.InvalidChoice);
    }

    private static TurnExecution Discard(TurnExecution execution, PlayerId actor, ImmutableList<ObjectId> cards) =>
        execution.CompleteTurnAction(state =>
        {
            ArgumentNullException.ThrowIfNull(cards);
            var hand = state.In(ZoneKey.Of(Zone.Hand, actor));
            if (actor != state.Turn.ActivePlayer || cards.Count != DiscardCount(state)
                || cards.Distinct().Count() != cards.Count || cards.Any(id => !hand.Contains(id)))
                throw Reject(CommandRejection.InvalidChoice);
            // Submitted order is the player's chosen final graveyard top-first order.
            foreach (var id in cards.Reverse())
                state = ZoneTransitions.Move(state, new(id, ZoneKey.Of(Zone.Graveyard, actor))).State;
            return state with
            {
                Objects = state.Objects.ToImmutableDictionary(pair => pair.Key, pair => pair.Value.IsPermanent
                    ? pair.Value with { Damage = 0, DealtDeathtouchDamage = false } : pair.Value),
            };
        });

    private static int DiscardCount(GameState state)
    {
        var player = state.Player(state.Turn.ActivePlayer);
        if (player.MaxHandSize < 0)
            throw new NotSupportedException("Negative hand limits are unsupported.");
        return Math.Max(0, state.In(ZoneKey.Of(Zone.Hand, player.Id)).Count - player.MaxHandSize);
    }

    private PlayerId Actor(ClaimsPrincipal principal)
    {
        if (principal is null || principal.Identity?.IsAuthenticated != true)
            throw Reject(CommandRejection.Unauthenticated);
        var subjects = principal.FindAll(ClaimTypes.NameIdentifier).Select(c => c.Value).ToArray();
        if (subjects.Length != 1 || !_seats.TryGetValue(subjects[0], out var actor))
            throw Reject(CommandRejection.UnknownSeat);
        return actor;
    }

    private PlayerId? Decision(Frame frame)
    {
        if (frame.Cast is { } cast)
            return cast.Actor;
        var execution = frame.Execution;
        var state = execution.State;
        if (execution.Boundary == ExecutionBoundary.Priority)
            return state.Priority.Holder;
        if (execution.Boundary != ExecutionBoundary.TurnAction)
            return null;
        var active = state.Player(state.Turn.ActivePlayer).HasLost ? TurnExecution.Next(state, state.Turn.ActivePlayer) : state.Turn.ActivePlayer;
        return state.Turn.Step == Step.DeclareBlockers ? _combat.NextDefender(execution) ?? active : active;
    }

    private static Frame ClearUndo(Frame frame) => frame with { ManaUndo = ImmutableStack<TurnExecution>.Empty };
    private ImmutableDictionary<PlayerId, Guid> NewRequests() => _seats.Values.ToImmutableDictionary(p => p, _ => Guid.NewGuid());
    private static CommandRejectedException Reject(CommandRejection reason) => new(reason);

    private SessionView Project(PlayerId viewer) => Project(_frame, viewer, _revision, _requests[viewer]);

    private SessionView Project(Frame frame, PlayerId viewer, long revision, Guid request) => new(GameId, revision, request,
        ZoneStateView.For(frame.Cast?.Proposed ?? frame.Execution.State, viewer),
        Decision(frame) == viewer ? Prompt(frame, viewer) : null, frame.Policies[viewer]);
}
