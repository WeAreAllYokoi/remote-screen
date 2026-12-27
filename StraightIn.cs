using ADMG101.ModApi.Symbols;
using EmeraldExpansion.Sdk;

namespace EmeraldExpansion.Mods.RemoteScreen;

/// <summary>
/// Takes a player straight into their game each time it starts, after a reset too: past the copyright notice, the intro, the title screen
/// and the main menu. The game still loads the save and sets up its main menu, then goes where CONTINUE would, or NEW GAME without a save.
/// A save it can't read at all is left to the main menu, which says so.
/// </summary>
internal sealed class StraightIn
{
    // gMain.state while the copyright notice is set up and shown, intro.c: the last one ends it
    private const byte NoticeBegins = 0, NoticeEnds = 140;

    // gSaveFileStatus, save.h
    private const int SaveEmpty = 0, SaveLoaded = 1;

    // Colors reach the screen a frame after the game sets them
    private const int FramesToBlack = 2;

    // The game on this thread: told whether the player should see it, whether it's on its way in, and the frames until it's seen
    [ThreadStatic] private static Action<bool>? t_show;
    [ThreadStatic] private static bool t_isOnItsWay;
    [ThreadStatic] private static int t_framesLeft;

    private readonly ExpansionGame _game;
    private readonly uint _state, _tasks, _taskSize, _taskFunction, _saveStatus, _colors, _fadedColors, _notice;

    public StraightIn(ExpansionGame game)
    {
        _game = game;
        var task = game.Layout.Struct("Task");
        (_tasks, _taskSize, _taskFunction) = (game.Symbols.Address("gTasks"), (uint)task.Size, (uint)task["func"].Offset);
        _state = game.Symbols.Address("gMain") + (uint)game.Layout.Struct("Main")["state"].Offset;
        _saveStatus = game.Symbols.Address("gSaveFileStatus");
        (_colors, _fadedColors) = (game.Symbols.Address("gPlttBufferUnfaded"), game.Symbols.Address("gPlttBufferFaded"));
        _notice = game.Symbols.Address("CB2_InitCopyrightScreenAfterBootup") | 1;
        game.Functions.Wrap("CB2_InitCopyrightScreenAfterBootup", PassNotice);
        game.Functions.Wrap("Task_MainMenuCheckSaveFile", PassMenu);
    }

    /// <summary>
    /// The game's thread, before its first frame is over: from now on it goes straight in. <paramref name="show"/> hears false when it starts
    /// again, and true once the player is in.
    /// </summary>
    public static void Begin(Action<bool> show) => (t_show, t_isOnItsWay) = (show, true);

    /// <summary>The game's thread, once for each frame.</summary>
    public static void EndFrame()
    {
        if (t_framesLeft > 0 && --t_framesLeft == 0)
        {
            t_show?.Invoke(true);
        }
    }

    private void PassNotice(GuestContext context, Action next)
    {
        byte state = context.Read8(_state);
        if (t_show is { } show && state == NoticeBegins)
        {
            show(false);
            (t_isOnItsWay, t_framesLeft) = (true, 0);
        }
        else if (t_isOnItsWay && state < NoticeEnds)
        {
            context.Write8(_state, NoticeEnds);
        }

        next();

        // The notice is over and the save is loaded
        if (t_isOnItsWay && _game.Main.Callback2 != _notice)
        {
            _game.Functions.Call(context, "SetMainCallback2", _game.Symbols.Address("CB2_InitMainMenu") | 1);
        }
    }

    private void PassMenu(GuestContext context, Action next)
    {
        if (!t_isOnItsWay)
        {
            next();
            return;
        }

        uint task = context.Argument(0);
        (t_isOnItsWay, t_framesLeft) = (false, FramesToBlack);
        switch (context.Read16(_saveStatus) & 0xFF)
        {
            case SaveLoaded:
                Blacken(context);
                _game.Functions.Call(context, "SetMainCallback2", _game.Symbols.Address("CB2_ContinueSavedGame") | 1);
                _game.Functions.Call(context, "DestroyTask", task);
                break;
            case SaveEmpty when _game.Symbols.TryGetAddress("Task_NewGameBirchSpeech_Init", out _):
                Blacken(context);
                context.Write32(_tasks + (task * _taskSize) + _taskFunction, _game.Symbols.Address("Task_NewGameBirchSpeech_Init") | 1);
                break;
            default:
                next();
                break;
        }
    }

    // The main menu is still fading in from white; the game fades in from black
    private void Blacken(GuestContext context)
    {
        _game.Functions.Call(context, "ResetPaletteFade");
        context.Write16(_colors, 0);
        context.Write16(_fadedColors, 0);
    }
}
