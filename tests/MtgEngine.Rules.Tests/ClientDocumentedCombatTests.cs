using MtgEngine.Cards;
using MtgEngine.Rules.Engine;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Zones;

namespace MtgEngine.Rules.Tests;

/// <summary>Regressions from official client documentation, not live differential captures.</summary>
public sealed class ClientDocumentedCombatTests
{
    private static readonly PlayerId AttackingPlayer = new(0);
    private static readonly PlayerId DefendingPlayer = new(1);

    [Fact]
    public void Arena_published_damage_example_kills_small_blocker_and_preserves_large_blocker()
    {
        // Official published Arena example (2024-11-11):
        // https://www.magic.wizards.com/en/news/mtg-arena/mtg-arena-announcements-november-11-2024
        // Seed the final 8/6 stats explicitly. Fanatical Strength and temporary power/toughness
        // effects are outside this subset, so this does not test casting or expiring the buff.
        var (combat, execution, attacker, small, large) = AtDamage();
        var damaged = combat.DealDamage(execution, AttackingPlayer,
            [new(attacker, ImmutableDictionary<ObjectId, int>.Empty.Add(small, 3).Add(large, 1))]);

        Assert.Equal(10, damaged.State.Objects[attacker].Damage);
        Assert.Equal(3, damaged.State.Objects[small].Damage);
        Assert.Equal(1, damaged.State.Objects[large].Damage);
        Assert.Equal(ExecutionBoundary.Checkpoint, damaged.Boundary);

        var result = combat.CompleteCheckpoint(damaged);
        Assert.False(result.State.Objects.ContainsKey(attacker));
        Assert.False(result.State.Objects.ContainsKey(small));
        Assert.Equal(1, result.State.Objects[large].Damage);
        Assert.Equal(execution.State.Objects[attacker].CardInstanceId,
            Assert.Single(result.State.Objects.Values, o => o.Zone == ZoneKey.Of(Zone.Graveyard, AttackingPlayer)).CardInstanceId);
        Assert.Single(result.State.In(ZoneKey.Of(Zone.Graveyard, DefendingPlayer)));
        Assert.All(result.State.Players, player => Assert.Equal(20, player.Life));
    }

    [Fact]
    public void Mtgo_documented_removal_of_assignment_order_allows_nonlethal_split()
    {
        // Official deployed-rule change, not a claim that this exact game was captured:
        // https://www.mtgo.com/news/mtgo-blog-111224 (Duel Scene, November 12, 2024).
        // With no trample, a player may split damage without assigning lethal to either blocker.
        var (combat, execution, attacker, small, large) = AtDamage();
        var damaged = combat.DealDamage(execution, AttackingPlayer,
            [new(attacker, ImmutableDictionary<ObjectId, int>.Empty.Add(small, 2).Add(large, 2))]);
        var result = combat.CompleteCheckpoint(damaged);

        Assert.False(result.State.Objects.ContainsKey(attacker));
        Assert.Equal(2, result.State.Objects[small].Damage);
        Assert.Equal(2, result.State.Objects[large].Damage);
        Assert.Empty(result.State.In(ZoneKey.Of(Zone.Graveyard, DefendingPlayer)));
        Assert.Equal(2, result.State.In(ZoneKey.Shared(Zone.Battlefield)).Count);
        Assert.All(result.State.Players, player => Assert.Equal(20, player.Life));
    }

    private static (BasicCombat Combat, TurnExecution Execution, ObjectId Attacker, ObjectId Small, ObjectId Large) AtDamage()
    {
        var attackerCard = Creature("documented-attacker", "4", "4");
        var smallCard = Creature("documented-small-blocker", "2", "3");
        var largeCard = Creature("documented-final-large-blocker", "8", "6");
        var actions = new BasicActions([new(attackerCard, BasicBehavior.Creature),
            new(smallCard, BasicBehavior.Creature), new(largeCard, BasicBehavior.Creature)]);
        var combat = new BasicCombat(actions);
        var state = GameSetup.Create([PlayerState.Create(AttackingPlayer, "Attacker", 20),
            PlayerState.Create(DefendingPlayer, "Defender", 20)]);
        (state, var attacker) = Add(state, attackerCard, AttackingPlayer);
        (state, var small) = Add(state, smallCard, DefendingPlayer);
        (state, var large) = Add(state, largeCard, DefendingPlayer);
        var execution = TurnExecution.Start(state, AttackingPlayer).CompleteBasicTurnAction();
        execution = AdvanceToTurnAction(combat, execution, Step.DeclareAttackers);
        execution = combat.DeclareAttackers(execution, AttackingPlayer, [new(attacker, DefendingPlayer)]);
        execution = AdvanceToTurnAction(combat, execution, Step.DeclareBlockers);
        execution = combat.DeclareBlockers(execution, DefendingPlayer, [new(small, attacker), new(large, attacker)]);
        return (combat, AdvanceToTurnAction(combat, execution, Step.CombatDamage), attacker, small, large);
    }

    private static TurnExecution AdvanceToTurnAction(BasicCombat combat, TurnExecution execution, Step step)
    {
        for (var count = 0; count < 40; count++)
        {
            if (execution.Boundary == ExecutionBoundary.TurnAction && execution.State.Turn.Step == step)
                return execution;
            execution = execution.Boundary switch
            {
                ExecutionBoundary.Checkpoint => combat.CompleteCheckpoint(execution),
                ExecutionBoundary.Priority => execution.Pass(execution.State.Priority.Holder!.Value),
                _ => throw new InvalidOperationException("Unexpected boundary in documented combat example."),
            };
        }
        throw new InvalidOperationException("Documented combat example failed to reach the expected step.");
    }

    private static (GameState State, ObjectId Id) Add(GameState state, CardDefinition definition, PlayerId owner)
    {
        state = GameSetup.AddCard(state, owner, definition, new(definition.OracleId));
        var move = ZoneTransitions.Move(state, new(new(state.LastObjectId), ZoneKey.Shared(Zone.Battlefield)));
        return (move.State, move.Current);
    }

    private static CardDefinition Creature(string name, string power, string toughness) => new(name, name, Layout.Normal,
        [new(name, FaceRole.Main, new(CardType.Creature), "{0}", new(power), new(toughness))]);
}
