using System;
using System.IO;
using System.Text;

using UnityEngine;

using WarcryBot;

// Writes each offline match played in the editor to its own file in Logs/BotMatches: the whole
// board before every action of either player, the action, the moves picked in fights and what
// the bot was thinking, so any turn can be set up again later. It only reads the game, and a
// problem in here never stops a match.
public static class MatchLog
{
    private static Multiplayer_GameManager currentMatch;
    private static string filePath;

    private static bool IsOn
    {
        get { return Application.isEditor && OfflineMatch.IsActive && Multiplayer_GameManager.Instance != null; }
    }

    /// <summary>
    /// The position right now on one line, for passing to Action once it's known the action went ahead.
    /// </summary>
    public static string Board()
    {
        if (!IsOn) { return null; }
        try
        {
            BotGameState state = BotSnapshot.Capture();
            StringBuilder text = new StringBuilder();
            text.Append($"BOARD turn={state.TurnNumber} player={state.Turn} canMove={state.MovementTurns} canAttack={(state.CanAttack ? 1 : 0)} externalUsed={(state.ExternalUsed ? 1 : 0)}");
            foreach (BotFigure figure in state.Figures)
            {
                text.Append($" | {ShortName(figure.ObjectName)} tile={figure.Tile}({state.Board.Names[figure.Tile]}) hp={figure.Hp}/{figure.MaxHp}")
                    .Append($" cooldowns={figure.GetCooldown(0)},{figure.GetCooldown(1)},{figure.GetCooldown(2)}")
                    .Append($" buffs[{BotSnapshot.Effects(figure.Buffs)}] debuffs[{BotSnapshot.Effects(figure.Debuffs)}] fresh={figure.FreshEffects}");
            }
            return text.ToString();
        }
        catch (Exception e) { return "BOARD unreadable: " + e.Message; }
    }

    public static void Action(string boardBefore, int player, string action)
    {
        if (boardBefore == null) { return; }
        Write(boardBefore);
        Write($"P{player} {action}");
    }

    public static void Note(string note) { Write("  " + note); }

    public static string ShortName(string objectName) { return objectName.Replace("_Figurine(Clone)", "").Replace("(Clone)", "").Replace("Player ", "P"); }
    public static string ShortName(UnityEngine.Object thing) { return thing != null ? ShortName(thing.name) : "nothing"; }

    private static void Write(string line)
    {
        if (!IsOn) { return; }
        try
        {
            if (currentMatch != Multiplayer_GameManager.Instance)
            {
                currentMatch = Multiplayer_GameManager.Instance;
                string folder = Path.Combine(Path.GetDirectoryName(Application.dataPath), "Logs", "BotMatches");
                Directory.CreateDirectory(folder);
                filePath = Path.Combine(folder, $"match_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.txt");
                Debug.Log("[MatchLog] Saving this match to " + filePath);
            }
            File.AppendAllText(filePath, line + "\n");
        }
        catch (Exception e) { Debug.LogWarning("[MatchLog] " + e.Message); }
    }
}
