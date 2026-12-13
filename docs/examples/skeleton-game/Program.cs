// THROWAWAY MODEL EXAMPLES: independent snapshots; performs no game actions.
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using MtgEngine.Domain.Cards;
using MtgEngine.Domain.Enums;
using MtgEngine.Domain.Models;
using GameStack = MtgEngine.Domain.Models.Stack;

// Illustrative local IDs, not catalog IDs. These definitions are external to Game.
Card[] definitions =
[
    new()
    {
        Id = "card-1",
        Faces = [new CardFace
        {
            Name = "Forest", Supertypes = ["Basic"], CardTypes = ["Land"],
            Subtypes = ["Forest"], RulesText = "({T}: Add {G}.)"
        }]
    },
    new()
    {
        Id = "card-2",
        Faces = [new CardFace
        {
            Name = "Ornithopter", ManaCost = "{0}", CardTypes = ["Artifact", "Creature"],
            Subtypes = ["Thopter"], Power = "0", Toughness = "2", RulesText = "Flying"
        }]
    }
];

ImmutableArray<CardCopy> copies =
[
    new() { CopyId = "copy-1", CardId = "card-1", OwnerId = "player-1" },
    new() { CopyId = "copy-2", CardId = "card-2", OwnerId = "player-1" },
    new() { CopyId = "copy-3", CardId = "card-1", OwnerId = "player-2" },
    new() { CopyId = "copy-4", CardId = "card-2", OwnerId = "player-1" },
    new() { CopyId = "copy-5", CardId = "card-2", OwnerId = "player-2" },
    new() { CopyId = "copy-6", CardId = "card-1", OwnerId = "player-2" },
    new() { CopyId = "copy-7", CardId = "card-2", OwnerId = "player-1" },
    new() { CopyId = "copy-8", CardId = "card-2", OwnerId = "player-1" },
    // Reference-shape examples only: these Ornithopters are not legal commanders.
    new() { CopyId = "copy-9", CardId = "card-2", OwnerId = "player-1" },
    new() { CopyId = "copy-10", CardId = "card-2", OwnerId = "player-2" }
];

var commander = new Game
{
    Id = "game-1",
    Type = GameType.Commander,
    CardCopies = copies,
    // Shape only: these Ornithopters are not legal commanders. copy-7 is on the battlefield.
    CommanderCardCopyIds = [copies[6].CopyId, copies[9].CopyId],
    Players =
    [
        new Player { Id = "player-1", Name = "Alice", Life = 38 },
        new Player { Id = "player-2", Name = "Bob", Life = 35 }
    ],
    CurrentTurn = new Turn
    {
        Number = 5,
        ActivePlayerId = "player-1",
        CurrentPhase = new Phase { Type = PhaseType.PrecombatMain },
        CurrentStep = null
    },
    Board = new Board
    {
        Libraries =
        [
            new Library { PlayerId = "player-1", Cards =
            [
                copies[0], copies[1]
            ] },
            new Library { PlayerId = "player-2", Cards =
            [copies[2]] }
        ],
        Hands =
        [
            new Hand { PlayerId = "player-1", Cards =
            [copies[3]] },
            new Hand { PlayerId = "player-2" }
        ],
        Graveyards =
        [
            new Graveyard { PlayerId = "player-1" },
            new Graveyard { PlayerId = "player-2", Cards =
            [copies[4]] }
        ],
        Exile = new Exile
        {
            Cards =
        [copies[5]]
        },
        Battlefield = new Battlefield
        {
            Permanents =
        [new Permanent { Id = "permanent-1", CardCopyId = copies[6].CopyId, OwnerId = "player-1", ControllerId = "player-2" }]
        },
        Stack = new GameStack
        {
            Items =
        [new StackItem { Id = "stack-1", CardCopyId = copies[7].CopyId, ControllerId = "player-1", Type = StackItemType.Spell }]
        },
        CommandZone = new CommandZone
        {
            Items =
        [
            new CommandZoneItem { Id = "command-1", CardCopyId = copies[8].CopyId },
            new CommandZoneItem { Id = "command-2", CardCopyId = copies[9].CopyId }
        ]
        }
    }
};

// An independent shape example, not the result of advancing the Commander snapshot.
var modern = new Game
{
    Id = "game-modern",
    Type = GameType.Modern,
    Players =
    [
        new Player { Id = "modern-player-1", Name = "Casey", Life = 18 },
        new Player { Id = "modern-player-2", Name = "Drew", Life = 16 }
    ],
    CardCopies = [],
    CurrentTurn = new Turn
    {
        Number = 3,
        ActivePlayerId = "modern-player-1",
        CurrentPhase = new Phase
        {
            Type = PhaseType.Beginning,
            Steps = [StepType.Untap, StepType.Upkeep, StepType.Draw]
        },
        CurrentStep = StepType.Upkeep
    },
    Board = new Board
    {
        Libraries =
        [new Library { PlayerId = "modern-player-1" }, new Library { PlayerId = "modern-player-2" }],
        Hands =
        [new Hand { PlayerId = "modern-player-1" }, new Hand { PlayerId = "modern-player-2" }],
        Graveyards =
        [new Graveyard { PlayerId = "modern-player-1" }, new Graveyard { PlayerId = "modern-player-2" }],
        Exile = new Exile(),
        Battlefield = new Battlefield(),
        Stack = new GameStack
        {
            // Top first. These illustrative source identities are absent from this board.
            Items =
            [
                new StackItem
                {
                    Id = "modern-stack-1", ControllerId = "modern-player-2",
                    Type = StackItemType.ActivatedAbility, CardCopyId = null,
                    AbilitySource = new AbilitySource { Type = AbilitySourceType.Permanent, Id = "modern-source-1" }
                },
                new StackItem
                {
                    Id = "modern-stack-2", ControllerId = "modern-player-1",
                    Type = StackItemType.TriggeredAbility, CardCopyId = null,
                    AbilitySource = new AbilitySource { Type = AbilitySourceType.StackItem, Id = "modern-source-2" }
                }
            ]
        },
        CommandZone = null
    }
};

// A separate pre-turn shape; this does not implement setup or assign a starting life total.
var standardBeforeTurn = new Game
{
    Id = "game-standard-before-turn",
    Type = GameType.Standard,
    Players =
    [
        new Player { Id = "standard-player-1", Name = "Erin", Life = 20 },
        new Player { Id = "standard-player-2", Name = "Finley", Life = 20 }
    ],
    CardCopies = [],
    CurrentTurn = null,
    Board = new Board
    {
        Libraries =
        [new Library { PlayerId = "standard-player-1" }, new Library { PlayerId = "standard-player-2" }],
        Hands =
        [new Hand { PlayerId = "standard-player-1" }, new Hand { PlayerId = "standard-player-2" }],
        Graveyards =
        [new Graveyard { PlayerId = "standard-player-1" }, new Graveyard { PlayerId = "standard-player-2" }],
        Exile = new Exile(),
        Battlefield = new Battlefield(),
        Stack = new GameStack(),
        CommandZone = null
    }
};

var options = new JsonSerializerOptions { WriteIndented = true };
options.Converters.Add(new JsonStringEnumConverter());
// The wrapper is only for inspection. It is not a new production model or API contract.
Console.WriteLine(JsonSerializer.Serialize(new
{
    Definitions = definitions,
    Snapshots = new { Commander = commander, Modern = modern, StandardBeforeTurn = standardBeforeTurn }
}, options));
