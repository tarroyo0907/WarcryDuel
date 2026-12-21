using System.Collections;
using System.Collections.Generic;

using UnityEngine;

using static Multiplayer_GameManager;

// Plays the bot's side of an offline match. For now every choice is random among the
// legal ones, except that it takes the goal when it can reach it.
public class BotController : MonoBehaviour
{
    private const float ThinkingTime = 1.5f;
    private const float PauseAfterMove = 0.75f;
    private const float MoveTimeout = 10f;
    private const float CombatTimeout = 60f;
    private const float MinMovePickTime = 1f;
    private const float MaxMovePickTime = 2.5f;
    private const string TargetGoal = "PlayerOneGoalSpace";
    private static readonly string[] MoveButtons = { "Move1Button", "Move2Button", "Move3Button" };

    private Multiplayer_Player player;

    private void Awake()
    {
        player = GetComponent<Multiplayer_Player>();
        Multiplayer_GameManager.OnChangeTurn += TurnChanged;
        Multiplayer_Player.OnBattleStart += BattleStarted;
        Multiplayer_GameManager.OnInitiateMoveEffect += MoveEffectStarted;
    }

    private void OnDestroy()
    {
        Multiplayer_GameManager.OnChangeTurn -= TurnChanged;
        Multiplayer_Player.OnBattleStart -= BattleStarted;
        Multiplayer_GameManager.OnInitiateMoveEffect -= MoveEffectStarted;
    }

    #region Turns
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

        // Moving onto the goal ends the match
        if (!IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState)) { yield break; }

        // A fight ends the turn by itself once it's over
        if (AttackRandomTarget())
        {
            float startTime = Time.time;
            yield return new WaitUntil(() => !IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState) ||
                                             Time.time - startTime > CombatTimeout);
            yield break;
        }

        PlayerUI.EndTurnOnServer();
    }

    // Returns the figure that started moving, or null if the bot had no legal move
    private Figurine MoveRandomFigure()
    {
        List<(Figurine figure, Tile tile)> moves = new List<(Figurine, Tile)>();
        foreach (Figurine figure in BotFigures())
        {
            if (figure.debuffs.ContainsKey(FigurineEffect.StatusEffects.Wait)) { continue; }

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

    // Returns true if a fight started
    private bool AttackRandomTarget()
    {
        if (!Multiplayer_GameManager.Instance.CanAttack) { return false; }

        List<(Figurine figure, Figurine target)> attacks = new List<(Figurine, Figurine)>();
        foreach (Figurine figure in BotFigures())
        {
            if (figure.CurrentSpacePos.name.Contains("Bench")) { continue; }

            foreach (GameObject target in figure.GetPossibleTargets())
            {
                attacks.Add((figure, target.GetComponent<Figurine>()));
            }
        }

        while (attacks.Count > 0)
        {
            int index = Random.Range(0, attacks.Count);
            (Figurine figure, Figurine target) = attacks[index];
            if (player.BotAttack(figure, target)) { return true; }
            attacks.RemoveAt(index);
        }
        return false;
    }

    private List<Figurine> BotFigures()
    {
        List<Figurine> figures = new List<Figurine>();
        foreach (Figurine figure in FindObjectsByType<Figurine>(FindObjectsSortMode.None))
        {
            if (figure.Team == player.playerTeam && figure.CurrentSpacePos != null &&
                !figure.CurrentSpacePos.name.Contains("Infirmary"))
            {
                figures.Add(figure);
            }
        }
        return figures;
    }
    #endregion

    #region Combat
    private void BattleStarted(Multiplayer_Player attacker)
    {
        StartCoroutine(PickCombatMove());
    }

    private IEnumerator PickCombatMove()
    {
        // Wait a moment, like a player reading the battle screen. The bot only looks at
        // its own figure: the server already holds the human's choice, so reading it
        // would be cheating.
        yield return new WaitForSeconds(Random.Range(MinMovePickTime, MaxMovePickTime));

        // Set already when its figure can't fight
        if (player.combatMove != null || player.playerBattleFigure == null) { yield break; }

        Figurine figure = player.playerBattleFigure;
        FigurineMove[] moves = { figure.move1, figure.move2, figure.move3 };
        List<string> usable = new List<string>();
        for (int i = 0; i < moves.Length; i++)
        {
            FigurineMove move = moves[i];
            if (move != null && figure.moveCooldowns.ContainsKey(move) && figure.moveCooldowns[move] == 0 &&
                move.moveType != FigurineMove.moveTypes.Passive && move.moveType != FigurineMove.moveTypes.External)
            {
                usable.Add(MoveButtons[i]);
            }
        }

        if (usable.Count == 0)
        {
            Debug.LogWarning($"[Bot] {figure.name} has no usable combat move");
            yield break;
        }

        FindFirstObjectByType<BattleUI>().SelectMoveForBot(player, usable[Random.Range(0, usable.Count)]);
    }

    private void MoveEffectStarted(FigurineEffect.MoveEffects moveEffect)
    {
        if ((int)Multiplayer_GameManager.Instance.MoveEffectState == OfflineMatch.BotPlayerID)
        {
            StartCoroutine(PickMoveEffectTile());
        }
    }

    private IEnumerator PickMoveEffectTile()
    {
        yield return new WaitForSeconds(ThinkingTime);

        // Pushback: the bot picks where the enemy figure is pushed
        List<Tile>[] reachable = player.enemyBattleFigure.GetPossiblePositions();
        if (reachable == null || reachable[0].Count == 0) { yield break; }

        player.BotCompleteMoveEffect(reachable[0][Random.Range(0, reachable[0].Count)]);
    }
    #endregion

    private static bool IsBotTurn(MultiplayerBattleState state)
    {
        return (int)state == OfflineMatch.BotPlayerID;
    }
}
