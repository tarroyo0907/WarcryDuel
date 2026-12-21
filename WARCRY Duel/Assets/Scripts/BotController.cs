using System.Collections;
using System.Collections.Generic;

using UnityEngine;

using static Multiplayer_GameManager;

// Takes the bot's turns in an offline match. For now it makes one random legal move,
// takes the goal when it can reach it, and never attacks.
public class BotController : MonoBehaviour
{
    private const float ThinkingTime = 1.5f;
    private const float PauseAfterMove = 0.75f;
    private const float MoveTimeout = 10f;
    private const string TargetGoal = "PlayerOneGoalSpace";

    private Multiplayer_Player player;

    private void Awake()
    {
        player = GetComponent<Multiplayer_Player>();
        Multiplayer_GameManager.OnChangeTurn += TurnChanged;
    }

    private void OnDestroy()
    {
        Multiplayer_GameManager.OnChangeTurn -= TurnChanged;
    }

    private void TurnChanged(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        if (IsBotTurn(newState)) { StartCoroutine(TakeTurn()); }
    }

    private IEnumerator TakeTurn()
    {
        yield return new WaitForSeconds(ThinkingTime);
        if (!IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState)) { yield break; }

        Figurine movedFigure = null;
        bool stoppedMoving = false;
        Figurine.FigurineHandler handler = figure => { if (figure == movedFigure) { stoppedMoving = true; } };
        Figurine.OnStopMoving += handler;

        movedFigure = MoveRandomFigure();
        if (movedFigure != null)
        {
            float startTime = Time.time;
            yield return new WaitUntil(() => stoppedMoving || Time.time - startTime > MoveTimeout);
            yield return new WaitForSeconds(PauseAfterMove);
        }
        Figurine.OnStopMoving -= handler;

        if (IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState)) { PlayerUI.EndTurnOnServer(); }
    }

    // Returns the figure that started moving, or null if the bot had no legal move
    private Figurine MoveRandomFigure()
    {
        List<(Figurine figure, Tile tile)> moves = new List<(Figurine, Tile)>();
        foreach (Figurine figure in FindObjectsByType<Figurine>(FindObjectsSortMode.None))
        {
            if (figure.Team != player.playerTeam || figure.CurrentSpacePos == null ||
                figure.CurrentSpacePos.name.Contains("Infirmary") ||
                figure.debuffs.ContainsKey(FigurineEffect.StatusEffects.Wait))
            {
                continue;
            }

            List<Tile>[] reachable = figure.GetPossiblePositions();
            if (reachable == null) { continue; }

            foreach (List<Tile> tiles in reachable)
            {
                foreach (Tile tile in tiles)
                {
                    if (tile.name == TargetGoal && player.BotMoveFigure(figure, tile)) { return figure; }
                    if (!moves.Contains((figure, tile))) { moves.Add((figure, tile)); }
                }
            }
        }

        // Try in random order, in case the server rejects one
        while (moves.Count > 0)
        {
            int index = Random.Range(0, moves.Count);
            (Figurine figure, Tile tile) = moves[index];
            if (player.BotMoveFigure(figure, tile)) { return figure; }
            moves.RemoveAt(index);
        }
        return null;
    }

    private static bool IsBotTurn(MultiplayerBattleState state)
    {
        return (int)state == OfflineMatch.BotPlayerID;
    }
}
