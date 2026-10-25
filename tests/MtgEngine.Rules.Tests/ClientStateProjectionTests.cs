using System.Text.Json;
using MtgEngine.Cards;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Views;
using MtgEngine.Rules.Zones;

namespace MtgEngine.Rules.Tests;

/// <summary>Independent tests for public state categories observed in Arena client parsing.
/// These are projection-contract tests, not captured Arena match comparisons.</summary>
public sealed class ClientStateProjectionTests
{
    private static readonly PlayerId Owner = new(0);
    private static readonly PlayerId Other = new(1);

    private static GameState State()
    {
        var definition = new CardDefinition("fixture", "Fixture", Layout.Normal,
            [new Face("Fixture", FaceRole.Main, new TypeLine(CardType.Creature), Power: new("3"), Toughness: new("4"))]);
        var state = GameSetup.Create([PlayerState.Create(Owner, "One", 20), PlayerState.Create(Other, "Two", 20)]);
        state = GameSetup.AddCard(state, Owner, definition, "fixture");
        state = GameSetup.AddCard(state, Other, definition, "fixture");
        var attacker = ZoneTransitions.Move(state, new(new(1), ZoneKey.Shared(Zone.Battlefield)));
        var blocker = ZoneTransitions.Move(attacker.State, new(new(2), ZoneKey.Shared(Zone.Battlefield)));
        return blocker.State with
        {
            Turn = new(1, Owner, Step.FirstStrikeCombatDamage, 0),
            Priority = new(Other, []),
            Combat = new(Owner, ImmutableDictionary<ObjectId, CombatTarget>.Empty.Add(attacker.Current, new(Other, null)),
                ImmutableDictionary<ObjectId, ImmutableList<ObjectId>>.Empty.Add(attacker.Current, [blocker.Current]), true, true)
            {
                DefendingPlayers = [Other],
                BlockersDeclaredBy = [Other],
            },
            Objects = blocker.State.Objects.SetItem(blocker.Current, blocker.State.Objects[blocker.Current] with { Damage = 2 }),
            Players = blocker.State.Players.SetItem(0, blocker.State.Player(Owner) with { Mana = new(1, 2, 0, 0, 0, 0) }),
        };
    }

    [Fact]
    public void View_discloses_current_turn_priority_mana_damage_and_combat_to_both_players()
    {
        var state = State();
        foreach (var viewer in new[] { Owner, Other })
        {
            var view = ZoneStateView.For(state, viewer);
            Assert.Equal(new ZoneTurnView(1, Step.FirstStrikeCombatDamage, Owner, Other), view.Turn);
            Assert.Equal(new ManaPool(1, 2, 0, 0, 0, 0), view.Players[0].Mana);
            var field = view.Zones.Single(z => z.Key.Zone == Zone.Battlefield);
            Assert.Equal(2, field.Objects.Single(o => o.Owner == Other).Damage);
            Assert.True(field.Objects.Single(o => o.Owner == Other).SummoningSick);
            var attack = Assert.Single(view.Combat!.Attackers);
            Assert.Equal(Other, attack.DefendingPlayer);
            Assert.Equal(attack.Attacker, Assert.Single(view.Combat.Blocks).Attacker);
            Assert.Single(view.Combat.Blocks[0].Blockers);
        }
    }

    [Fact]
    public void Bounced_blocker_is_not_projected_but_empty_block_entry_preserves_blocked_status()
    {
        var state = State();
        var blocker = Assert.Single(state.Combat!.Blockers.Values)[0];
        var bounced = ZoneTransitions.Move(state, new(blocker, ZoneKey.Of(Zone.Hand, Other)));
        var view = ZoneStateView.For(bounced.State, Owner);
        Assert.Empty(Assert.Single(view.Combat!.Blocks).Blockers);
        Assert.Single(view.Combat.Attackers);
        var hand = view.Zones.Single(z => z.Key == ZoneKey.Of(Zone.Hand, Other));
        Assert.Equal(1, hand.Count);
        Assert.Empty(hand.Objects);
        var allIds = view.Zones.SelectMany(z => z.Objects).Select(o => o.Id);
        Assert.DoesNotContain(bounced.Current, allIds);
        Assert.DoesNotContain(blocker, allIds);
    }

    [Fact]
    public void Control_changed_or_departed_attacker_is_omitted_from_combat_projection()
    {
        var state = State();
        var attacker = Assert.Single(state.Combat!.Attackers.Keys);
        var changed = ZoneTransitions.ChangeController(state, attacker, Other);
        Assert.Empty(ZoneStateView.For(changed, Owner).Combat!.Attackers);
        Assert.Empty(ZoneStateView.For(changed, Owner).Combat!.Blocks);
        var bounced = ZoneTransitions.Move(state, new(attacker, ZoneKey.Of(Zone.Hand, Owner)));
        Assert.Empty(ZoneStateView.For(bounced.State, Other).Combat!.Attackers);
    }

    [Fact]
    public void Public_result_excludes_arbitrary_internal_reason_and_retains_loss_status()
    {
        var state = State();
        state = state with
        {
            Outcome = new([Owner], false, "private internal reason"),
            Priority = PriorityState.None,
            Players = state.Players.SetItem(1, state.Player(Other) with { HasLost = true }),
        };
        var view = ZoneStateView.For(state, Other);
        Assert.Equal(Owner, Assert.Single(view.Outcome!.Winners));
        Assert.False(view.Outcome.Draw);
        Assert.True(view.Players[1].HasLost);
        Assert.Null(view.Turn!.PriorityHolder);
        Assert.DoesNotContain("private internal reason", JsonSerializer.Serialize(view), StringComparison.Ordinal);
    }
}
