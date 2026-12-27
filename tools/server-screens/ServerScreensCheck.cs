using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;
using EmeraldExpansion.Sdk.Data;

namespace EmeraldExpansion.Mods.ServerScreensCheck;

/// <summary>
/// Opens one screen that shows the player's own character, the first time R is pressed on the map. server_screens.py names the screen
/// and the character in the server's environment, and reads "drawn" in its log as proof that the game drew them there.
/// </summary>
public sealed class ServerScreensCheck : IMod
{
    /// <inheritdoc/>
    public void Load(Mod mod)
    {
        var game = ExpansionSdk.Attach(mod);
        game.Config.ConfigureNamed("OW_CHARACTER_CREATION", "TRUE");

        // A player's PC has the mod too, to make its picture again, but opens nothing
        mod.Provide<Func<GuestContext, byte[], byte[]>>(ModKey.Of(mod.Manifest.Id, "make-picture"), (_, how) => OwnPicture.Make(how[0]));
        if (Environment.GetEnvironmentVariable("SERVER_SCREENS_SCREEN") is { Length: > 0 } screen)
        {
            byte[] look = Convert.FromHexString(Environment.GetEnvironmentVariable("SERVER_SCREENS_LOOK") ?? "");
            byte gender = byte.Parse(Environment.GetEnvironmentVariable("SERVER_SCREENS_GENDER") ?? "0", System.Globalization.CultureInfo.InvariantCulture);
            new ScreenOpener(mod, game, screen, look, gender).Hook();
        }
    }
}

/// <summary>A picture of 2x2 pieces that only this mod makes, drawn off the piece grid as the Trainer Card's portrait is.</summary>
internal static class OwnPicture
{
    public const int Side = 16, Size = Side * Side / 2, X = 3, Y = 5;

    // Every pixel one of the 15 colors, in no order that is likely to be anywhere in the game
    public static byte[] Make(byte seed)
    {
        var random = new Random(seed);
        return [.. Enumerable.Range(0, Size).Select(_ => (byte)(random.Next(1, 16) | (random.Next(1, 16) << 4)))];
    }
}

/// <summary>Puts the character on the player and opens the screen.</summary>
internal sealed class ScreenOpener
{
    private const ushort RButton = 0x100;
    private const uint ThumbCode = 1;

    // constants/map_groups.h, constants/opponents.h, constants/trainers.h, constants/battle_dome.h and species.h in the game's source
    private const uint BattleFrontierWest = 4 | (26 << 8), Mudkip = 258, Treecko = 252;
    private const ushort Sidney = 261;
    private const uint TrainerPlayer = 311;
    private const byte InfoCardNextOpponent = 0;

    private readonly Mod _mod;
    private readonly ExpansionGame _game;
    private readonly string _screen;
    private readonly byte[] _look;
    private readonly byte _gender;
    private Action<GuestContext, string, byte[], uint, int>? _recordMade;
    private bool _isOpen, _isDrawn;

    public ScreenOpener(Mod mod, ExpansionGame game, string screen, byte[] look, byte gender) =>
        (_mod, _game, _screen, _look, _gender) = (mod, game, screen, look, gender);

    public void Hook()
    {
        _mod.AllModsLoaded += () =>
        {
            if (_mod.Providers.TryGetKeyed<Action<GuestContext, string, byte[], uint, int>>(ModKey.Of("remote-screen", "record-made"), out var record, out _))
            {
                _recordMade = record;
            }
        };

        uint keys = _game.Symbols.Address("gMain") + (uint)_game.Layout.Struct("Main")["newKeys"].Offset;
        _game.Functions.HookReturn("CB2_Overworld", context =>
        {
            if (!_isOpen && (Guest.Memory.Read16(keys) & RButton) != 0)
            {
                _isOpen = true;
                WearLook(context);
                Open(context);
            }
        });
        foreach (string drawing in (string[])["ADMG_DrawCharacterPicture", "ADMG_ShowPlayerIconOnSprite"])
        {
            _game.Functions.HookReturn(drawing, _ => SayDrawn());
        }

        if (_screen == "mod-picture")
        {
            _game.Functions.Wrap("ADMG_DrawPlayerOnWindow", (context, next) =>
            {
                uint window = context.Argument(0);
                next();
                DrawOwnPicture(context, window);
            });
        }
    }

    private void SayDrawn()
    {
        if (_isOpen && !_isDrawn)
        {
            _isDrawn = true;
            _mod.Log.Info("drawn");
        }
    }

    private uint Save2 => Guest.Memory.Read32(_game.Symbols.Address("gSaveBlock2Ptr"));

    private void WearLook(GuestContext context)
    {
        var save = _game.Layout.Struct("SaveBlock2");
        context.WriteBytes(Save2 + (uint)save["characterLook"].Offset, _look);
        context.Write8(Save2 + (uint)save["playerGender"].Offset, _gender);
    }

    private void Open(GuestContext context)
    {
        uint back = _game.Symbols.Address("CB2_ReturnToField") | ThumbCode;
        switch (_screen)
        {
            case "trainer-card" or "mod-picture":
                Call(context, "CleanupOverworldWindowsAndTilemaps");
                Call(context, "ShowPlayerTrainerCard", back);
                break;
            case "booth":
                Call(context, "CleanupOverworldWindowsAndTilemaps");
                Call(context, "ADMG_OpenCharacterBooth", back, 0);
                break;
            case "hall-of-fame":
                Call(context, "GameClear");
                break;
            case "region-map":
                OpenWith(context, "CB2_OpenFlyMap");
                break;
            case "pokedex-size":
                Call(context, "GetSetPokedexFlag", Treecko, 2);     // seen
                Call(context, "GetSetPokedexFlag", Treecko, 3);     // caught
                OpenWith(context, "CB2_OpenPokedex");
                break;
            case "frontier-map":
                // The map marks the player only in the Battle Frontier or Artisan Cave
                uint save1 = Guest.Memory.Read32(_game.Symbols.Address("gSaveBlock1Ptr"));
                context.Write32(save1 + (uint)_game.Layout.Struct("SaveBlock1")["location"].Offset, BattleFrontierWest);
                Call(context, "CleanupOverworldWindowsAndTilemaps");
                Call(context, "ShowFrontierPass", back);
                break;
            case "elite-four-opening":
                var trainer = _game.Layout.Struct("_TrainerBattleParameter")["opponentA"];
                context.Write16(_game.Symbols.Address("gTrainerBattleParameter") + (uint)trainer.Offset, Sidney);
                Call(context, "BattleTransition_StartOnField", (uint)MugshotTransition(context));
                break;
            case "dome-card":
                OpenDomeCard(context);
                break;
            default:
                throw new InvalidOperationException($"There's no screen named {_screen}.");
        }
    }

    // What the game itself picks for this trainer
    private byte MugshotTransition(GuestContext context) => (byte)Call(context, "GetTrainerBattleTransition");

    private void OpenWith(GuestContext context, string callback)
    {
        Call(context, "CleanupOverworldWindowsAndTilemaps");
        Call(context, "SetMainCallback2", _game.Symbols.Address(callback) | ThumbCode);
    }

    // The player's own card in the Battle Dome, as the game shows the next opponent
    private void OpenDomeCard(GuestContext context)
    {
        uint frontier = Save2 + (uint)_game.Layout.Struct("SaveBlock2")["frontier"].Offset;
        uint selected = frontier + (uint)_game.Layout.Struct("BattleFrontier")["selectedPartyMons"].Offset;
        for (uint i = 0; i < 3; i++)
        {
            Call(context, "ScriptGiveMon", Mudkip + i, 50, 0);
            context.Write16(selected + (i * 2), (ushort)(i + 1));
        }

        Call(context, "InitDomeTrainers");
        uint task = Call(context, "CreateTask", _game.Symbols.Address("Task_ShowTourneyInfoCard") | ThumbCode, 0);
        var layout = _game.Layout.Struct("Task");
        uint data = _game.Symbols.Address("gTasks") + (task * (uint)layout.Size) + (uint)layout["data"].Offset;
        context.Write16(data, 0);
        context.Write16(data + 2, (ushort)Call(context, "TrainerIdToDomeTournamentId", TrainerPlayer));
        context.Write16(data + 4, InfoCardNextOpponent);
        Call(context, "CleanupOverworldWindowsAndTilemaps");
        Call(context, "SetMainCallback2", _game.Symbols.Address("CB2_TourneyTree") | ThumbCode);
    }

    // Made, told to the player's PC, copied to the window and freed, all in one frame. Its tiles come after 16 colors in the
    // memory they're allocated with, as the game's own character pictures have them.
    private void DrawOwnPicture(GuestContext context, uint window)
    {
        const byte Seed = 7;
        const int PaletteBytes = 32;
        uint block = Call(context, "Alloc_", PaletteBytes + OwnPicture.Size, 0), picture = block + PaletteBytes;
        context.WriteBytes(picture, OwnPicture.Make(Seed));
        _recordMade?.Invoke(context, _mod.Manifest.Id, [Seed], picture, OwnPicture.Size);
        Call(context, "BlitBitmapRectToWindow", window, picture, 0, 0, OwnPicture.Side, OwnPicture.Side, OwnPicture.X, OwnPicture.Y, OwnPicture.Side, OwnPicture.Side);
        Call(context, "Free", block);
    }

    private uint Call(GuestContext context, string function, params uint[] arguments) => _game.Functions.Call(context, function, arguments).Value;
}
