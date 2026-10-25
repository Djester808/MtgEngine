using MtgEngine.Cards;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Zones;

namespace MtgEngine.Rules.Engine;

public sealed partial class BasicActions
{
    internal void RequireCast(TurnExecution execution, PlayerId actor, ObjectId id)
    {
        execution.RequirePriority(actor);
        ValidateWorld(execution.State);
        var card = HandCard(execution.State, actor, id);
        if (Support(card).Behavior == BasicBehavior.Land)
            throw new InvalidOperationException("A land cannot be cast.");
        if (card.Face.Types.Types != CardType.Instant)
            RequireMain(execution.State, actor);
    }

    internal GameState ProposeCast(TurnExecution execution, PlayerId actor, ObjectId id, out ObjectId spell)
    {
        RequireCast(execution, actor, id);
        var move = ZoneTransitions.Move(execution.State, new(id, ZoneKey.Shared(Zone.Stack), Controller: actor));
        spell = move.Current;
        return move.State with
        {
            Priority = new(null, execution.State.Priority.PassedInSuccession),
            Objects = move.State.Objects.SetItem(spell, move.State.Objects[spell] with { Stack = new(null, null, [], [], [], null, false) }),
        };
    }

    internal GameState SelectCastTarget(GameState state, ObjectId spell, ObjectId? target, PlayerId? player)
    {
        var card = state.Objects[spell];
        ValidateTarget(state, Support(card).Behavior, target, player, requireLegal: true);
        return state with
        {
            Objects = state.Objects.SetItem(spell, card with
            {
                Stack = new(null, null, target is { } id ? [id] : [], player is { } p ? [p] : [], [], null, false),
            }),
        };
    }

    internal TurnExecution PayCast(TurnExecution original, PlayerId actor, GameState proposed, ObjectId spell, ManaPool payment) =>
        original.Act(actor, _ =>
        {
            ValidateWorld(proposed);
            var card = proposed.Objects[spell];
            var stack = card.Stack!;
            ValidateTarget(proposed, Support(card).Behavior, stack.Targets.Count == 0 ? null : stack.Targets.Single(),
                stack.TargetPlayers.Count == 0 ? null : stack.TargetPlayers.Single(), requireLegal: true);
            return SetPlayer(proposed, proposed.Player(actor) with
            {
                Mana = BasicMana.Pay(proposed.Player(actor).Mana, payment, card.Face.ManaCost),
            });
        });
}
