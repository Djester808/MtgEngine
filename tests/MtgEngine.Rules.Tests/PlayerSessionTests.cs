using System.Security.Claims;
using System.Text.Json;
using MtgEngine.Cards;
using MtgEngine.Rules.Engine;
using MtgEngine.Rules.Sessions;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Views;
using MtgEngine.Rules.Zones;

namespace MtgEngine.Rules.Tests;

public sealed partial class PlayerSessionTests
{
    private static readonly PlayerId A = new(0);
    private static readonly PlayerId B = new(1);
    private static readonly ManaPool White = new(1, 0, 0, 0, 0, 0);
    private static readonly ManaPool Blue = new(0, 1, 0, 0, 0, 0);
    private static readonly CardDefinition Plains = new("plains", "Plains", Layout.Normal,
        [new("Plains", FaceRole.Main, new(CardType.Land, Supertype.Basic, ["Plains"]))]);
    private static readonly CardDefinition Island = new("island", "Island", Layout.Normal,
        [new("Island", FaceRole.Main, new(CardType.Land, Supertype.Basic, ["Island"]))]);
    private static readonly CardDefinition Bear = Creature("Bear", "{W}");
    private static readonly CardDefinition Bounce = new("bounce", "Bounce", Layout.Normal,
        [new("Bounce", FaceRole.Main, new(CardType.Instant), "{U}", OracleText: "Return target creature to its owner's hand.")]);
    private static readonly CardDefinition Life = new("life", "Life", Layout.Normal,
        [new("Life", FaceRole.Main, new(CardType.Instant), "{W}", OracleText: "Target player gains 3 life.")]);

    private static CardDefinition Creature(string name, string cost = "{0}", int power = 2, int toughness = 2, string? text = null) =>
        new(name, name, Layout.Normal, [new(name, FaceRole.Main, new(CardType.Creature), cost, new(power.ToString()), new(toughness.ToString()), OracleText: text)]);

    private sealed record Table(PlayerSession Session, ImmutableList<ObjectId> Cards);

    private static ClaimsPrincipal Principal(PlayerId player) => new(new ClaimsIdentity(
        [new Claim(ClaimTypes.NameIdentifier, "subject-" + player.Value)], "test-host"));

    private static Table Create(params (CardDefinition Card, PlayerId Owner, Zone Zone)[] cards) => Create(2, null, cards);

    private static Table Create(int seats, Func<GameState, GameState>? adjust, params (CardDefinition Card, PlayerId Owner, Zone Zone)[] cards)
    {
        var state = GameSetup.Create(Enumerable.Range(0, seats).Select(i => PlayerState.Create(new(i), "Seat " + i, 20)));
        var ids = ImmutableList.CreateBuilder<ObjectId>();
        foreach (var (card, owner, zone) in cards)
        {
            state = GameSetup.AddCard(state, owner, card, card.OracleId);
            var id = new ObjectId(state.LastObjectId);
            if (zone != Zone.Library)
            {
                var moved = ZoneTransitions.Move(state, new(id, ZoneTopology.IsPersonal(zone) ? ZoneKey.Of(zone, owner) : ZoneKey.Shared(zone)));
                state = moved.State;
                id = moved.Current;
            }
            ids.Add(id);
        }
        var supported = cards.Select(c => c.Card).DistinctBy(c => c.OracleId).Select(card =>
        {
            var type = card.Faces[0].Types.Types;
            var behavior = type == CardType.Land ? BasicBehavior.Land : type.HasFlag(CardType.Creature) ? BasicBehavior.Creature
                : card.OracleId == "bounce" ? BasicBehavior.ReturnCreature : BasicBehavior.GainLife;
            var keywords = (card.Faces[0].OracleText ?? "").Split('\n').Select(line =>
                Enum.TryParse<BasicKeyword>(line.Replace(" ", "", StringComparison.Ordinal), out var keyword) ? (BasicKeyword?)keyword : null)
                .OfType<BasicKeyword>().ToImmutableHashSet();
            return new BasicCard(card, behavior, behavior == BasicBehavior.GainLife ? 3 : 0) { Keywords = keywords };
        });
        if (adjust is not null)
            state = adjust(state);
        return new(new(state, A, supported, state.Players.ToDictionary(p => "subject-" + p.Id.Value, p => p.Id)), ids.ToImmutable());
    }

    private static SessionView Read(PlayerSession session, PlayerId actor) => session.View(Principal(actor));
    private static SessionCommand Envelope(SessionView view, PlayerCommand command) => new(view.GameId, view.Revision, view.RequestId, command);
    private static SessionView Send(PlayerSession session, PlayerId actor, PlayerCommand command) =>
        session.Submit(Principal(actor), Envelope(Read(session, actor), command));
    private static ZoneView Pile(SessionView view, Zone zone, PlayerId? player = null) =>
        view.Game.Zones.Single(z => z.Key == new ZoneKey(zone, player));

    private static (PlayerId Actor, SessionView View) Decision(PlayerSession session)
    {
        var players = Read(session, A).Game.Players;
        foreach (var player in players)
        {
            var view = Read(session, player.Id);
            if (view.Prompt is not null)
                return (player.Id, view);
        }
        throw new InvalidOperationException("No active decision.");
    }

    private static SessionView Reach(PlayerSession session, InteractionKind kind, Step step, PlayerId actor)
    {
        for (var i = 0; i < 100; i++)
        {
            var (deciding, view) = Decision(session);
            if (deciding == actor && view.Prompt!.Kind == kind && view.Game.Turn!.Step == step)
                return view;
            PlayerCommand command = view.Prompt!.Kind switch
            {
                InteractionKind.Priority => new PassPriority(),
                InteractionKind.Attackers => new DeclareAttackers([]),
                InteractionKind.Blockers => new DeclareBlockers([]),
                InteractionKind.Damage => new AssignDamage([]),
                InteractionKind.Discard => new DiscardCards(view.Prompt.DiscardCandidates.Take(view.Prompt.DiscardCount).ToImmutableList()),
                _ => throw new InvalidOperationException("Unexpected staged cast."),
            };
            Send(session, deciding, command);
        }
        throw new InvalidOperationException("Expected decision was not reached.");
    }

    [Fact]
    public void Authentication_and_seat_binding_cannot_be_supplied_by_a_command()
    {
        var table = Create();
        Assert.Equal(CommandRejection.Unauthenticated, Assert.Throws<CommandRejectedException>(() => table.Session.View(new())).Reason);
        Assert.Equal(CommandRejection.UnknownSeat, Assert.Throws<CommandRejectedException>(() => Read(table.Session, new(2))).Reason);
        var view = Read(table.Session, B);
        Assert.Null(view.Prompt);
        Assert.Equal(CommandRejection.WrongActor, Assert.Throws<CommandRejectedException>(() => Send(table.Session, B, new PassPriority())).Reason);
        var otherToken = Read(table.Session, A).RequestId;
        Assert.Equal(CommandRejection.StaleRequest, Assert.Throws<CommandRejectedException>(() => table.Session.Submit(Principal(B),
            Envelope(view, new PassPriority()) with { RequestId = otherToken })).Reason);
        Assert.Equal(view.Revision, Read(table.Session, B).Revision);
    }

    [Fact]
    public void Wrong_game_stale_revision_and_replayed_request_do_not_mutate_state()
    {
        var session = Create().Session;
        var original = Read(session, A);
        var command = Envelope(original, new PassPriority());
        Assert.Equal(CommandRejection.WrongGame, Assert.Throws<CommandRejectedException>(() => session.Submit(Principal(A), command with { GameId = Guid.NewGuid() })).Reason);
        session.Submit(Principal(A), command);
        Assert.Equal(CommandRejection.StaleRequest, Assert.Throws<CommandRejectedException>(() => session.Submit(Principal(A), command)).Reason);
        var current = Read(session, B);
        Assert.NotNull(current.Prompt);
        Assert.Equal(original.Revision + 1, current.Revision);
        Assert.Equal(CommandRejection.StaleRequest, Assert.Throws<CommandRejectedException>(() => session.Submit(Principal(B),
            Envelope(current, new PassPriority()) with { Revision = original.Revision })).Reason);
    }

    [Fact]
    public async Task Concurrent_submissions_consume_one_request_exactly_once()
    {
        var table = Create((Plains, A, Zone.Hand));
        var view = Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        var command = Envelope(view, new PlayLand(table.Cards[0]));
        async Task<bool> Attempt() => await Task.Run(() =>
        {
            try
            { table.Session.Submit(Principal(A), command); return true; }
            catch (CommandRejectedException error) { Assert.Equal(CommandRejection.StaleRequest, error.Reason); return false; }
        });
        var results = await Task.WhenAll(Attempt(), Attempt());
        Assert.Single(results, success => success);
        Assert.Single(Pile(Read(table.Session, A), Zone.Battlefield).Objects);
        Assert.Equal(view.Revision + 1, Read(table.Session, A).Revision);
    }

    [Fact]
    public void Offered_actions_obey_timing_cost_and_viewer_disclosure()
    {
        var secret = Creature("opponent-private-card");
        var table = Create((Plains, A, Zone.Hand), (Bear, A, Zone.Hand), (secret, B, Zone.Hand));
        var upkeep = Read(table.Session, A);
        Assert.Equal(new[] { new OfferedAction(OfferedActionKind.Pass) }, upkeep.Prompt!.Actions);
        var main = Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        Assert.Contains(new(OfferedActionKind.PlayLand, table.Cards[0]), main.Prompt!.Actions);
        Assert.DoesNotContain(main.Prompt.Actions, action => action.Kind == OfferedActionKind.BeginCast);
        Assert.DoesNotContain("opponent-private-card", JsonSerializer.Serialize(main), StringComparison.Ordinal);
        var afterLand = Send(table.Session, A, new PlayLand(table.Cards[0]));
        Assert.Contains(new(OfferedActionKind.BeginCast, table.Cards[1]), afterLand.Prompt!.Actions);
        Assert.DoesNotContain(afterLand.Prompt.Actions, action => action.Kind == OfferedActionKind.PlayLand);
        Assert.Null(Read(table.Session, B).Prompt);
    }

    [Fact]
    public void Staged_creature_payment_keeps_priority_closed_until_commit_and_retains_spell_identity()
    {
        var table = Create((Plains, A, Zone.Battlefield), (Bear, A, Zone.Hand));
        Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        var proposal = Send(table.Session, A, new BeginCast(table.Cards[1]));
        Assert.Equal(InteractionKind.Payment, proposal.Prompt!.Kind);
        var spell = proposal.Prompt.Casting!.Spell;
        Assert.Equal(spell, Assert.Single(Pile(Read(table.Session, B), Zone.Stack).Objects).Id);
        Assert.Null(proposal.Game.Turn!.PriorityHolder);
        Assert.Null(Read(table.Session, B).Prompt);
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, B, new PassPriority()));
        var tapped = Send(table.Session, A, new TapMana(table.Cards[0]));
        Assert.Equal(White, tapped.Prompt!.Casting!.Payment!.Pool);
        Assert.True(tapped.Prompt.Casting.Payment.CanUndo);
        var committed = Send(table.Session, A, new PayAndCast(White));
        Assert.Equal(InteractionKind.Priority, committed.Prompt!.Kind);
        Assert.Equal(A, committed.Game.Turn!.PriorityHolder);
        Assert.Equal(spell, Assert.Single(Pile(committed, Zone.Stack).Objects).Id);
        Assert.Equal(ManaPool.Empty, committed.Game.Players[0].Mana);
        Send(table.Session, A, new PassPriority());
        var resolved = Send(table.Session, B, new PassPriority());
        Assert.Empty(Pile(resolved, Zone.Stack).Objects);
        Assert.Contains(Pile(resolved, Zone.Battlefield).Objects, obj => obj.Printed!.Name == "Bear" && obj.Id != spell);
    }

    [Fact]
    public void Target_stage_is_separate_and_candidates_are_current_public_objects()
    {
        var table = Create((Island, A, Zone.Battlefield), (Bounce, A, Zone.Hand), (Bear, B, Zone.Battlefield), (Bear, B, Zone.Hand));
        var proposal = Send(table.Session, A, new BeginCast(table.Cards[1]));
        Assert.Equal(InteractionKind.Targets, proposal.Prompt!.Kind);
        Assert.Equal(new[] { table.Cards[2] }, proposal.Prompt.Casting!.Targets.Objects);
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new TapMana(table.Cards[0])));
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new SelectTarget(table.Cards[3])));
        Assert.Equal(proposal.Revision, Read(table.Session, A).Revision);
        var payment = Send(table.Session, A, new SelectTarget(table.Cards[2]));
        Assert.Equal(InteractionKind.Payment, payment.Prompt!.Kind);
        Assert.Equal(table.Cards[2], payment.Prompt.Casting!.SelectedObject);
        Assert.Equal(table.Cards[2], Assert.Single(Assert.Single(Pile(Read(table.Session, B), Zone.Stack).Objects).Targets));
        Send(table.Session, A, new TapMana(table.Cards[0]));
        Send(table.Session, A, new PayAndCast(Blue));
        Send(table.Session, A, new PassPriority());
        Send(table.Session, B, new PassPriority());
        var result = Read(table.Session, A);
        Assert.Equal(2, Pile(result, Zone.Hand, B).Count);
        Assert.Empty(Pile(result, Zone.Hand, B).Objects);
    }

    [Fact]
    public void Cancel_restores_mana_and_hand_but_never_reuses_announced_object_ids()
    {
        var table = Create((Plains, A, Zone.Battlefield), (Bear, A, Zone.Hand));
        Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        var proposal = Send(table.Session, A, new BeginCast(table.Cards[1]));
        var previousSpell = proposal.Prompt!.Casting!.Spell;
        Send(table.Session, A, new TapMana(table.Cards[0]));
        var cancelled = Send(table.Session, A, new CancelCast());
        Assert.Empty(Pile(cancelled, Zone.Stack).Objects);
        Assert.Equal(table.Cards[1], Assert.Single(Pile(cancelled, Zone.Hand, A).Objects).Id);
        Assert.False(Assert.Single(Pile(cancelled, Zone.Battlefield).Objects).Tapped);
        Assert.Equal(ManaPool.Empty, cancelled.Game.Players[0].Mana);
        var next = Send(table.Session, A, new BeginCast(table.Cards[1]));
        Assert.True(next.Prompt!.Casting!.Spell.Value > previousSpell.Value);
        Assert.Throws<CommandRejectedException>(() => table.Session.Submit(Principal(A), Envelope(proposal, new CancelCast())));
    }

    [Fact]
    public void Invalid_payment_is_atomic_and_mana_can_be_undone_only_before_submission()
    {
        var table = Create((Plains, A, Zone.Battlefield), (Bear, A, Zone.Hand));
        Reach(table.Session, InteractionKind.Priority, Step.PrecombatMain, A);
        Send(table.Session, A, new BeginCast(table.Cards[1]));
        var tapped = Send(table.Session, A, new TapMana(table.Cards[0]));
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new PayAndCast(Blue)));
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new PayAndCast(null!)));
        Assert.Equal(tapped.Revision, Read(table.Session, A).Revision);
        var undone = Send(table.Session, A, new UndoMana());
        Assert.Equal(ManaPool.Empty, undone.Prompt!.Casting!.Payment!.Pool);
        Assert.False(undone.Prompt.Casting.Payment.CanUndo);
        Send(table.Session, A, new TapMana(table.Cards[0]));
        Send(table.Session, A, new PayAndCast(White));
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new UndoMana()));
    }

    [Fact]
    public void Priority_mana_undo_stops_at_a_pass_or_cast_information_boundary()
    {
        var table = Create((Plains, A, Zone.Battlefield));
        var tapped = Send(table.Session, A, new TapMana(table.Cards[0]));
        Assert.True(tapped.Prompt!.CanUndoMana);
        var undone = Send(table.Session, A, new UndoMana());
        Assert.False(undone.Prompt!.CanUndoMana);
        Assert.False(Assert.Single(Pile(undone, Zone.Battlefield).Objects).Tapped);
        Send(table.Session, A, new TapMana(table.Cards[0]));
        Send(table.Session, A, new PassPriority());
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, B, new UndoMana()));
    }

    [Fact]
    public void Life_gain_target_choices_exclude_nonparticipants_and_resolve_normally()
    {
        var table = Create((Plains, A, Zone.Battlefield), (Life, A, Zone.Hand));
        var targets = Send(table.Session, A, new BeginCast(table.Cards[1]));
        Assert.Equal(new[] { A, B }, targets.Prompt!.Casting!.Targets.Players);
        Assert.Throws<CommandRejectedException>(() => Send(table.Session, A, new SelectTarget(Player: new(2))));
        Send(table.Session, A, new SelectTarget(Player: B));
        Send(table.Session, A, new TapMana(table.Cards[0]));
        Send(table.Session, A, new PayAndCast(White));
        Send(table.Session, A, new PassPriority());
        var result = Send(table.Session, B, new PassPriority());
        Assert.Equal(23, result.Game.Players[1].Life);
    }
}
