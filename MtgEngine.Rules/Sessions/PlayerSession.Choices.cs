using MtgEngine.Cards;
using MtgEngine.Rules.Engine;
using MtgEngine.Rules.State;

namespace MtgEngine.Rules.Sessions;

public sealed partial class PlayerSession
{
    private InteractionPrompt Prompt(Frame frame, PlayerId actor)
    {
        if (frame.Cast is { } cast)
        {
            var obj = cast.Proposed.Objects[cast.Spell];
            return new(cast.Stage)
            {
                Casting = new(cast.Spell, Targets(cast.Proposed, _actions.Support(obj).Behavior),
                    cast.Stage == InteractionKind.Payment
                        ? new(obj.Face.ManaCost!, cast.Proposed.Player(actor).Mana, ManaSources(cast.Proposed, actor), !cast.Undo.IsEmpty) : null,
                    obj.Stack!.Targets.Count == 0 ? null : obj.Stack.Targets[0],
                    obj.Stack.TargetPlayers.Count == 0 ? null : obj.Stack.TargetPlayers[0]),
            };
        }
        var execution = frame.Execution;
        var state = execution.State;
        if (execution.Boundary == ExecutionBoundary.Priority)
            return new(InteractionKind.Priority) { Actions = PriorityActions(execution, actor), CanUndoMana = !frame.ManaUndo.IsEmpty };
        return state.Turn.Step switch
        {
            Step.DeclareAttackers => new(InteractionKind.Attackers) { AttackCandidates = Attacks(execution, actor) },
            Step.DeclareBlockers => new(InteractionKind.Blockers) { BlockCandidates = Blocks(state, actor) },
            Step.FirstStrikeCombatDamage or Step.CombatDamage => new(InteractionKind.Damage) { DamageAssignments = Damage(state) },
            Step.Cleanup => new(InteractionKind.Discard)
            {
                DiscardCandidates = state.In(ZoneKey.Of(Zone.Hand, actor)),
                DiscardCount = DiscardCount(state),
            },
            _ => throw new InvalidOperationException("Unexpected interaction boundary."),
        };
    }

    private ImmutableList<OfferedAction> PriorityActions(TurnExecution execution, PlayerId actor)
    {
        execution.RequirePriority(actor);
        var state = execution.State;
        var result = ImmutableList.CreateBuilder<OfferedAction>();
        result.Add(new(OfferedActionKind.Pass));
        foreach (var id in state.In(ZoneKey.Of(Zone.Hand, actor)))
        {
            var obj = state.Objects[id];
            var support = _actions.Support(obj);
            if (support.Behavior == BasicBehavior.Land)
            {
                if (Permitted(() => _actions.PlayLand(execution, actor, id)))
                    result.Add(new(OfferedActionKind.PlayLand, id));
            }
            else if (Permitted(() => _actions.RequireCast(execution, actor, id)))
            {
                var targets = Targets(state, support.Behavior);
                if ((targets.Required == 0 || targets.Objects.Count + targets.Players.Count > 0) && CanPay(state, actor, obj.Face.ManaCost))
                    result.Add(new(OfferedActionKind.BeginCast, id));
            }
        }
        result.AddRange(ManaSources(state, actor).Select(source => new OfferedAction(OfferedActionKind.ProduceMana, source.Source)));
        return result.ToImmutable();
    }

    private static TargetChoices Targets(GameState state, BasicBehavior behavior) => behavior switch
    {
        BasicBehavior.Creature => new([], [], 0),
        BasicBehavior.GainLife => new([], state.Players.Where(p => !p.HasLost).Select(p => p.Id).ToImmutableList(), 1),
        BasicBehavior.ReturnCreature => new(state.In(ZoneKey.Shared(Zone.Battlefield))
            .Where(id => !state.Objects[id].PhasedOut && state.Objects[id].Face.Types.Types.HasFlag(CardType.Creature)).ToImmutableList(), [], 1),
        _ => throw new NotSupportedException("Unsupported target shape."),
    };

    private ImmutableList<ManaSourceChoice> ManaSources(GameState state, PlayerId actor) => state.In(ZoneKey.Shared(Zone.Battlefield))
        .Select(id => state.Objects[id])
        .Where(obj => obj.Controller == actor && !obj.Tapped && !obj.PhasedOut && _actions.Support(obj).Behavior == BasicBehavior.Land)
        .Select(obj =>
        {
            var color = BasicActions.LandColor(obj.Face);
            return new ManaSourceChoice(obj.Id, new(color == 0 ? 1 : 0, color == 1 ? 1 : 0, color == 2 ? 1 : 0,
                color == 3 ? 1 : 0, color == 4 ? 1 : 0, 0));
        }).ToImmutableList();

    private bool CanPay(GameState state, PlayerId actor, string? cost)
    {
        var (colored, generic) = BasicMana.Cost(cost);
        var available = BasicMana.Values(state.Player(actor).Mana).Select(v => (long)v).ToArray();
        foreach (var source in ManaSources(state, actor))
        {
            var production = BasicMana.Values(source.Produces);
            for (var i = 0; i < available.Length; i++)
                available[i] += production[i];
        }
        return available.Where((v, i) => v < colored[i]).Any() == false
            && available.Sum() - colored.Sum(v => (long)v) >= generic;
    }

    private ImmutableList<AttackDeclaration> Attacks(TurnExecution execution, PlayerId actor) =>
        execution.State.In(ZoneKey.Shared(Zone.Battlefield))
            .SelectMany(id => execution.State.Players.Where(p => !p.HasLost && p.Id != actor)
                .Select(p => new AttackDeclaration(id, p.Id)))
            .Where(attack => Permitted(() => _combat.DeclareAttackers(execution, actor, [attack])))
            .ToImmutableList();

    private ImmutableList<BlockChoices> Blocks(GameState state, PlayerId actor) => state.Combat!.Attackers.Keys
        .Select(attacker => new BlockChoices(attacker,
            state.In(ZoneKey.Shared(Zone.Battlefield)).Where(blocker => _combat.CanBlock(state, actor, blocker, attacker)).ToImmutableList(),
            state.Objects.TryGetValue(attacker, out var obj) && _actions.Has(obj, BasicKeyword.Menace) ? 2 : 1))
        .Where(choice => choice.Blockers.Count >= choice.MinimumIfBlocked).ToImmutableList();

    private ImmutableList<DamageChoices> Damage(GameState state)
    {
        var choices = ImmutableList.CreateBuilder<DamageChoices>();
        var combat = state.Combat!;
        foreach (var (id, target) in combat.Attackers)
        {
            if (!BasicCombat.IsCreature(state, id, combat.AttackingPlayer) || !_combat.DealsDamage(state, id))
                continue;
            var power = state.Objects[id].Face.Power!.Number!.Value;
            var declared = combat.Blockers.GetValueOrDefault(id, []);
            var blockers = declared.Where(b => BasicCombat.IsCreature(state, b, target.Player!.Value)).ToImmutableList();
            var trample = _actions.Has(state.Objects[id], BasicKeyword.Trample);
            if (power <= 0 || blockers.Count == 0 || (blockers.Count == 1 && !trample))
                continue;
            choices.Add(new(id, power, blockers.Select(b => new DamageRecipient(b,
                trample ? _combat.LethalAssignment(state, id, b) : 0)).ToImmutableList(),
                trample && !state.Player(target.Player!.Value).HasLost ? target.Player : null));
        }
        return choices.ToImmutable();
    }

    private static bool Permitted(Action operation)
    {
        try
        { operation(); return true; }
        catch (InvalidOperationException) { return false; }
    }
}
