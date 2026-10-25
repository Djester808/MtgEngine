using MtgEngine.Cards;
using MtgEngine.Rules.Engine;
using MtgEngine.Rules.Sessions;
using MtgEngine.Rules.State;

namespace MtgEngine.Rules.Tests;

public sealed partial class PlayerSessionTests
{
    [Fact]
    public void Full_control_overrides_auto_yield_and_stops_apply_to_the_correct_turn()
    {
        var table = Create();
        Send(table.Session, A, new SetPriorityPolicy(new(true, true, [], [])));
        Assert.NotNull(Read(table.Session, A).Prompt);
        Assert.Equal(Step.Upkeep, Read(table.Session, A).Game.Turn!.Step);
        Send(table.Session, B, new SetPriorityPolicy(new(false, true, [], [])));
        var main = Send(table.Session, A, new SetPriorityPolicy(new(false, true, [Step.PrecombatMain], [])));
        Assert.Equal(Step.PrecombatMain, main.Game.Turn!.Step);
        Assert.NotNull(main.Prompt);
        Send(table.Session, A, new PassPriority());
        var attack = Read(table.Session, A);
        Assert.Equal(InteractionKind.Attackers, attack.Prompt!.Kind);
    }

    [Fact]
    public void Auto_yield_never_skips_a_response_to_a_spell_on_the_stack()
    {
        var table = Create((Plains, A, Zone.Battlefield), (Life, A, Zone.Hand));
        Send(table.Session, B, new SetPriorityPolicy(new(false, true, [], [])));
        Send(table.Session, A, new BeginCast(table.Cards[1]));
        Send(table.Session, A, new SelectTarget(Player: A));
        Send(table.Session, A, new TapMana(table.Cards[0]));
        Send(table.Session, A, new PayAndCast(White));
        Send(table.Session, A, new PassPriority());
        var responder = Read(table.Session, B);
        Assert.Equal(InteractionKind.Priority, responder.Prompt!.Kind);
        Assert.Single(Pile(responder, Zone.Stack).Objects);
        Assert.Equal(20, responder.Game.Players[0].Life);
    }

    [Fact]
    public void Changing_preferences_invalidates_old_requests_and_can_be_done_by_a_waiting_seat()
    {
        var session = Create().Session;
        var before = Read(session, A);
        Send(session, B, new SetPriorityPolicy(new(false, true, [], [Step.Upkeep])));
        Assert.Equal(CommandRejection.StaleRequest, Assert.Throws<CommandRejectedException>(() =>
            session.Submit(Principal(A), Envelope(before, new PassPriority()))).Reason);
        Send(session, A, new PassPriority());
        Assert.NotNull(Read(session, B).Prompt);
        Assert.Throws<CommandRejectedException>(() => Send(session, B, new SetPriorityPolicy(new(false, true, [Step.Main], []))));
    }

    [Fact]
    public void Attack_and_block_choices_respect_flying_and_menace_and_hide_other_decisions()
    {
        var flyingMenace = Creature("AirMenace", text: "Flying\nMenace");
        var reach = Creature("Reach", text: "Reach");
        var table = Create((flyingMenace, A, Zone.Battlefield), (reach, B, Zone.Battlefield),
            (reach, B, Zone.Battlefield), (Bear, B, Zone.Battlefield));
        var attack = Reach(table.Session, InteractionKind.Attackers, Step.DeclareAttackers, A);
        Assert.Equal(new[] { new AttackDeclaration(table.Cards[0], B) }, attack.Prompt!.AttackCandidates);
        Assert.Null(Read(table.Session, B).Prompt);
        Send(table.Session, A, new DeclareAttackers([new(table.Cards[0], B)]));
        var block = Reach(table.Session, InteractionKind.Blockers, Step.DeclareBlockers, B);
        var candidates = Assert.Single(block.Prompt!.BlockCandidates);
        Assert.Equal(2, candidates.MinimumIfBlocked);
        Assert.Equal(new[] { table.Cards[1], table.Cards[2] }, candidates.Blockers);
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, B, new DeclareBlockers([new(table.Cards[1], table.Cards[0])])));
        Assert.Equal(block.Revision, Read(table.Session, B).Revision);
        Send(table.Session, B, new DeclareBlockers([new(table.Cards[1], table.Cards[0]), new(table.Cards[2], table.Cards[0])]));
        Assert.Null(Read(table.Session, B).Prompt);
    }

    [Fact]
    public void Damage_choices_expose_current_trample_thresholds_and_reject_illegal_spill_atomically()
    {
        var attacker = Creature("TramplingTouch", power: 4, toughness: 5, text: "Trample\nDeathtouch");
        var table = Create((attacker, A, Zone.Battlefield), (Bear, B, Zone.Battlefield), (Bear, B, Zone.Battlefield));
        Reach(table.Session, InteractionKind.Attackers, Step.DeclareAttackers, A);
        Send(table.Session, A, new DeclareAttackers([new(table.Cards[0], B)]));
        Reach(table.Session, InteractionKind.Blockers, Step.DeclareBlockers, B);
        Send(table.Session, B, new DeclareBlockers([new(table.Cards[1], table.Cards[0]), new(table.Cards[2], table.Cards[0])]));
        var damage = Reach(table.Session, InteractionKind.Damage, Step.CombatDamage, A);
        var choice = Assert.Single(damage.Prompt!.DamageAssignments);
        Assert.Equal(4, choice.Total);
        Assert.Equal(B, choice.TrampleRecipient);
        Assert.All(choice.Blockers, blocker => Assert.Equal(1, blocker.MinimumForTrample));
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A,
            new AssignDamage([new(table.Cards[0], ImmutableDictionary<ObjectId, int>.Empty, 4)])));
        Assert.Equal(damage.Revision, Read(table.Session, A).Revision);
        var result = Send(table.Session, A, new AssignDamage([new(table.Cards[0],
            ImmutableDictionary<ObjectId, int>.Empty.Add(table.Cards[1], 1).Add(table.Cards[2], 1), 2)]));
        Assert.Equal(18, result.Game.Players[1].Life);
        Assert.Equal(2, Pile(result, Zone.Graveyard, B).Count);
        Assert.Single(Pile(result, Zone.Battlefield).Objects);
    }

    [Fact]
    public void Staged_responses_resolve_one_at_a_time_and_do_not_follow_a_bounced_target()
    {
        var table = Create((Island, A, Zone.Battlefield), (Bounce, A, Zone.Hand),
            (Island, B, Zone.Battlefield), (Bounce, B, Zone.Hand), (Bear, B, Zone.Battlefield));
        CastBounce(table, A, table.Cards[1], table.Cards[0], table.Cards[4]);
        Send(table.Session, A, new PassPriority());
        CastBounce(table, B, table.Cards[3], table.Cards[2], table.Cards[4]);
        Assert.Equal(2, Pile(Read(table.Session, A), Zone.Stack).Count);
        Send(table.Session, B, new PassPriority());
        var firstResolution = Send(table.Session, A, new PassPriority());
        Assert.Single(Pile(firstResolution, Zone.Stack).Objects);
        Assert.Equal(A, firstResolution.Game.Turn!.PriorityHolder);
        Assert.Equal(1, Pile(firstResolution, Zone.Hand, B).Count);
        Assert.Empty(Assert.Single(Pile(firstResolution, Zone.Stack).Objects).Targets);
        Send(table.Session, A, new PassPriority());
        var secondResolution = Send(table.Session, B, new PassPriority());
        Assert.Empty(Pile(secondResolution, Zone.Stack).Objects);
        Assert.Equal(1, Pile(secondResolution, Zone.Hand, B).Count);
        Assert.Single(Pile(secondResolution, Zone.Graveyard, A).Objects);
    }

    private static void CastBounce(Table table, PlayerId actor, ObjectId spell, ObjectId land, ObjectId target)
    {
        Send(table.Session, actor, new BeginCast(spell));
        Send(table.Session, actor, new SelectTarget(target));
        Send(table.Session, actor, new TapMana(land));
        Send(table.Session, actor, new PayAndCast(Blue));
    }

    [Fact]
    public void Cleanup_discard_is_private_exact_and_preserves_players_chosen_graveyard_order()
    {
        var hand = Enumerable.Range(0, 9).Select(i => (Creature("hand" + i), A, Zone.Hand)).ToArray();
        var table = Create(hand);
        var discard = Reach(table.Session, InteractionKind.Discard, Step.Cleanup, A);
        Assert.Equal(2, discard.Prompt!.DiscardCount);
        Assert.Equal(9, discard.Prompt.DiscardCandidates.Count);
        Assert.Null(Read(table.Session, B).Prompt);
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new DiscardCards([table.Cards[0], table.Cards[0]])));
        var result = Send(table.Session, A, new DiscardCards([table.Cards[3], table.Cards[1]]));
        Assert.Equal(7, Pile(result, Zone.Hand, A).Count);
        Assert.Equal(new[] { "hand3", "hand1" }, Pile(result, Zone.Graveyard, A).Objects.Select(o => o.Printed!.Name));
        Assert.Equal(2, result.Game.Turn!.Number);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public void Multiplayer_requests_follow_priority_and_defending_seat_order(int seats)
    {
        var table = Create(seats, null, (Bear, A, Zone.Battlefield), (Bear, A, Zone.Library));
        for (var seat = 0; seat < seats; seat++)
        {
            Assert.NotNull(Read(table.Session, new(seat)).Prompt);
            Send(table.Session, new(seat), new PassPriority());
        }
        var main = Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        Assert.Equal(A, main.Game.Turn!.PriorityHolder);
        Reach(table.Session, InteractionKind.Attackers, Step.DeclareAttackers, A);
        Send(table.Session, A, new DeclareAttackers([new(table.Cards[0], new(seats - 1))]));
        Reach(table.Session, InteractionKind.Blockers, Step.DeclareBlockers, new(seats - 1));
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, B, new DeclareBlockers([])));
        Send(table.Session, new(seats - 1), new DeclareBlockers([]));
    }

    [Fact]
    public void Haste_cast_to_combat_win_finishes_session_and_rejects_further_commands()
    {
        var haste = Creature("FreeHaste", text: "Haste");
        var table = Create(2, state => state with { Players = state.Players.SetItem(1, state.Player(B) with { Life = 2 }) },
            (haste, A, Zone.Hand));
        Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        var proposal = Send(table.Session, A, new BeginCast(table.Cards[0]));
        Send(table.Session, A, new PayAndCast(ManaPool.Empty));
        Send(table.Session, A, new PassPriority());
        Send(table.Session, B, new PassPriority());
        var attacks = Reach(table.Session, InteractionKind.Attackers, Step.DeclareAttackers, A);
        var attacker = Assert.Single(attacks.Prompt!.AttackCandidates);
        Assert.NotEqual(proposal.Prompt!.Casting!.Spell, attacker.Attacker);
        Send(table.Session, A, new DeclareAttackers([attacker]));
        Reach(table.Session, InteractionKind.Blockers, Step.DeclareBlockers, B);
        Send(table.Session, B, new DeclareBlockers([]));
        Reach(table.Session, InteractionKind.Damage, Step.CombatDamage, A);
        var finished = Send(table.Session, A, new AssignDamage([]));
        Assert.Equal(A, Assert.Single(finished.Game.Outcome!.Winners));
        Assert.Null(finished.Prompt);
        Assert.True(finished.Game.Players[1].HasLost);
        Assert.Equal(CommandRejection.Finished, Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new PassPriority())).Reason);
    }
}
