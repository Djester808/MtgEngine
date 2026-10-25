using MtgEngine.Cards;
using MtgEngine.Rules.State;
using MtgEngine.Rules.Zones;

namespace MtgEngine.Rules.Views;

/// <summary>Minimal disclosure boundary for state/zone operations, independent of legacy gameplay DTOs.</summary>
public sealed record ZoneStateView(PlayerId Viewer, ImmutableList<ZonePlayerView> Players, ImmutableList<ZoneView> Zones)
{
    public ZoneTurnView? Turn { get; init; }
    public CombatView? Combat { get; init; }
    public ZoneOutcomeView? Outcome { get; init; }

    public static ZoneStateView For(GameState state, PlayerId viewer)
    {
        state.Validate();
        _ = state.Player(viewer);
        var zones = ZoneTopology.Keys(state.Players.Select(p => p.Id)).Select(key =>
        {
            var members = state.In(key);
            // Neither placeholders, positions nor object identifiers escape a hidden pile.
            var hidden = key.Zone == Zone.Library || (key.Zone == Zone.Hand && key.Player != viewer);
            return new ZoneView(key, members.Count, hidden ? [] : members.Select(id => Project(state, state.Objects[id], viewer)).ToImmutableList());
        }).ToImmutableList();
        return new(viewer, state.Players.Select(p => new ZonePlayerView(p.Id, p.Name, p.Life)
        {
            Mana = p.Mana,
            HasLost = p.HasLost,
        }).ToImmutableList(), zones)
        {
            Turn = new(state.Turn.Number, state.Turn.Step, state.Turn.ActivePlayer, state.Priority.Holder),
            Combat = ProjectCombat(state),
            Outcome = state.Outcome is { } outcome ? new(outcome.Winners, outcome.Draw) : null,
        };
    }

    private static CombatView? ProjectCombat(GameState state)
    {
        if (state.Combat is not { } combat)
            return null;
        // Combat snapshots can retain departed IDs to preserve blocked status. Never let those
        // references expose a card's new hidden location or present it as a current participant.
        var current = state.In(ZoneKey.Shared(Zone.Battlefield))
            .Where(id => !state.Objects[id].PhasedOut && !combat.RemovedFromCombat.Contains(id)).ToImmutableHashSet();
        var attacks = combat.Attackers.Where(pair => current.Contains(pair.Key)
            && state.Objects[pair.Key].Controller == combat.AttackingPlayer)
            .Select(pair => new CombatAttackView(pair.Key, pair.Value.Player,
                pair.Value.Permanent is { } target && current.Contains(target) ? target : null)).ToImmutableList();
        var attacking = attacks.Select(a => a.Attacker).ToImmutableHashSet();
        var blocks = combat.Blockers.Where(pair => attacking.Contains(pair.Key))
            .Select(pair => new CombatBlockView(pair.Key, pair.Value.Where(current.Contains).ToImmutableList())).ToImmutableList();
        return new(attacks, blocks, combat.AttackersDeclared, combat.BlockersDeclared)
        {
            DefendingPlayers = combat.DefendingPlayers,
            BlockersDeclaredBy = combat.BlockersDeclaredBy,
        };
    }

    private static ZoneObjectView Project(GameState state, GameObject obj, PlayerId viewer)
    {
        var controlled = obj.Zone.Zone is Zone.Battlefield or Zone.Stack;
        var canSee = !obj.FaceDown || (controlled && obj.Controller == viewer)
            || (obj.Zone.Zone == Zone.Exile && state.ExileLookPermissions.TryGetValue(obj.Id, out var viewers) && viewers.Contains(viewer));
        var printed = canSee ? new ZonePrintedCard(obj.Definition.OracleId, obj.Face.Name,
            obj.DeckSelection?.PrintingId, obj.DeckSelection?.Finish, obj.Face with
            {
                Types = obj.Face.Types with { Subtypes = obj.Face.Types.SubtypeList.ToImmutableList() },
            }) : null;
        return new(obj.Id, obj.Owner, controlled ? obj.Controller : null, obj.FaceDown, obj.Tapped, obj.PhasedOut, printed)
        {
            Damage = obj.IsPermanent ? obj.Damage : 0,
            SummoningSick = obj.IsPermanent && obj.SummoningSick,
            Targets = obj.Stack is { } stack ? stack.Targets.Where(id => state.Objects.TryGetValue(id, out var target)
                && target.IsPermanent).ToImmutableList() : [],
            TargetPlayers = obj.Stack?.TargetPlayers ?? [],
        };
    }
}

public sealed record ZonePlayerView(PlayerId Id, string Name, int Life)
{
    public ManaPool Mana { get; init; } = ManaPool.Empty;
    public bool HasLost { get; init; }
}
public sealed record ZoneTurnView(int Number, Step Step, PlayerId ActivePlayer, PlayerId? PriorityHolder);
/// <summary>Public result only; excludes arbitrary internal reason strings.</summary>
public sealed record ZoneOutcomeView(ImmutableList<PlayerId> Winners, bool Draw);
/// <summary>Visible members preserve authoritative order. Hidden zones contain only a count.</summary>
public sealed record ZoneView(ZoneKey Key, int Count, ImmutableList<ZoneObjectView> Objects);
/// <summary>No physical identity, timestamps, old/new links, choices or arbitrary state dictionaries.</summary>
public sealed record ZoneObjectView(ObjectId Id, PlayerId Owner, PlayerId? Controller, bool FaceDown,
    bool Tapped, bool PhasedOut, ZonePrintedCard? Printed)
{
    public int Damage { get; init; }
    public bool SummoningSick { get; init; }
    public ImmutableList<ObjectId> Targets { get; init; } = [];
    public ImmutableList<PlayerId> TargetPlayers { get; init; } = [];
}
/// <summary>Printed face data, not evaluated characteristics or executable abilities.</summary>
public sealed record ZonePrintedCard(string OracleId, string Name, string? PrintingId, CardFinish? Finish, Face Face);
