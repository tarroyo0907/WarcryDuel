using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;

using UnityEngine;

using WarcryBot;

using static Multiplayer_GameManager;

// Plays the bot's side of an offline match. It copies the live game into the bot's model,
// tries every legal whole turn there and plays out the opponent's best reply to the most
// promising ones (on background threads, so the game keeps running), then plays the best turn
// one action at a time, planning again whenever the game doesn't go the way the model said. In a fight it mixes its moves at random in the proportions that do best against
// any reply, without looking at what the player picked.
public class BotController : MonoBehaviour
{
    private const float ThinkingTime = 1.5f;
    private const float PauseAfterAction = 0.75f;
    private const float MoveTimeout = 10f;
    private const float CombatTimeout = 60f;
    private const float MinMovePickTime = 1f;
    private const float MaxMovePickTime = 2.5f;
    private const int MaxStepsPerTurn = 5;
    private static readonly string[] MoveButtons = { "Move1Button", "Move2Button", "Move3Button" };

    private Multiplayer_Player player;
    private BotEvaluator evaluator;
    private BotPlanner planner;

    // Where the bot's last few turns ended, so it doesn't shuffle back and forth forever
    private const int RememberedPositions = 8;
    private readonly Queue<string> recentPositions = new Queue<string>();

    // The turn being played: the bot keeps to it while the game goes the way the model said
    // it would, and plans again from the live position when it doesn't
    private BotTurnPlan currentPlan;
    private int nextAction;
    private string expectedPosition;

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
        if (ahead != null) { ahead.Stop = true; }       // its thread would keep going after the match
    }

    private void EnsurePlanner(BotBoard board)
    {
        if (planner != null) { return; }
        evaluator = new BotEvaluator(board);
        BotMemory memory = new BotMemory();
        planner = new BotPlanner(player.playerID, evaluator, Environment.TickCount, memory);
        ahead = new BotPlanner(player.playerID, evaluator, 0, memory) { Workers = Mathf.Max(1, Environment.ProcessorCount / 2) };
    }

    #region Turns
    private void TurnChanged(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        if (IsBotTurn(newState)) { StartCoroutine(TakeTurn()); }
        else if (newState == MultiplayerBattleState.PLAYERONETURN || newState == MultiplayerBattleState.PLAYERTWOTURN)
        {
            StopThinkingAhead();
            watching = StartCoroutine(ThinkAhead());
        }
    }

    // During the player's turn a second planner works out answers to the turns they're likeliest
    // to play. It shares the first one's memory, and leaves half of the processor alone.
    private const float LookInterval = 0.5f;
    private BotPlanner ahead;
    private Task thinkingAhead;
    private Coroutine watching;

    private IEnumerator ThinkAhead()
    {
        yield return WaitForBoardToSettle();
        string position = null;
        while (!IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState) && !IsGameOver())
        {
            // Starts over from the new position whenever the player does something
            if (!SectionManager.IsInfirmaryAnimating && !AnyMoving())
            {
                BotGameState state = BotSnapshot.Capture();
                string now = $"{BotPlanner.PositionKey(state)}{state.MovementTurns}{state.ExternalUsed}";
                if (now != position)
                {
                    position = now;
                    EnsurePlanner(state.Board);
                    ahead.Stop = true;
                    yield return new WaitUntil(() => thinkingAhead == null || thinkingAhead.IsCompleted);
                    ahead.Stop = false;
                    thinkingAhead = Task.Run(() => ahead.ThinkAhead(state));
                }
            }
            yield return new WaitForSeconds(LookInterval);
        }
        if (ahead != null) { ahead.Stop = true; }
    }

    private void StopThinkingAhead()
    {
        if (watching != null) { StopCoroutine(watching); }
        watching = null;
        if (ahead != null) { ahead.Stop = true; }
    }

    private IEnumerator TakeTurn()
    {
        // Thinks during the pause before the first action, once figures coming back from the
        // last fight have reached their tiles
        float turnStart = Time.time;
        StopThinkingAhead();
        yield return WaitForBoardToSettle();
        yield return new WaitUntil(() => thinkingAhead == null || thinkingAhead.IsCompleted);
        if (thinkingAhead != null && thinkingAhead.IsFaulted) { Debug.LogError($"[Bot] Thinking ahead failed: {thinkingAhead.Exception}"); }
        bool thoughtAhead = thinkingAhead != null;
        thinkingAhead = null;

        // Set when the game refuses a step the model allowed, so the bot doesn't retry it
        bool externalBlocked = false;
        bool moveBlocked = false;
        currentPlan = null;

        for (int step = 0; step < MaxStepsPerTurn; step++)
        {
            // Nothing happens while knocked-out figures walk to the infirmary
            yield return new WaitUntil(() => !SectionManager.IsInfirmaryAnimating);
            if (!IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState) || IsGameOver()) { yield break; }

            BotGameState state = BotSnapshot.Capture();
            if (externalBlocked) { state.ExternalUsed = true; }
            if (moveBlocked) { state.MovementTurns = 0; }
            EnsurePlanner(state.Board);
            if (step == 0 && thoughtAhead)
            {
                (int place, int steps) = ahead.Guess(state);
                string note = $"bot expected {ahead.Guesses} positions; " + (place > 0 ? $"this was number {place}, already looked at {steps} steps ahead" : "this wasn't one of them");
                Debug.Log($"[Bot] {note}");
                MatchLog.Note(note);
            }
            BotTurnPlan plan;
            if (currentPlan != null && nextAction < currentPlan.Actions.Count && expectedPosition != null &&
                BotPlanner.PositionKey(state) == expectedPosition)
            {
                plan = currentPlan;
            }
            else
            {
                Dictionary<string, int> recent = new Dictionary<string, int>();
                foreach (string position in recentPositions) { recent[position] = recent.TryGetValue(position, out int times) ? times + 1 : 1; }
                planner.RecentPositions = recent;

                Task<BotTurnPlan> thinking = Task.Run(() => planner.BestTurn(state));
                yield return new WaitUntil(() => thinking.IsCompleted);
                if (thinking.IsFaulted || thinking.Result == null || thinking.Result.Actions.Count == 0)
                {
                    Debug.LogError($"[Bot] Planning failed: {thinking.Exception}");
                    break;
                }
                plan = thinking.Result;
                if (step == 0) { yield return new WaitUntil(() => Time.time - turnStart >= ThinkingTime); }
                currentPlan = plan;
                nextAction = 0;
                Debug.Log($"[Bot] Plan: {plan}");
                MatchLog.Note("bot plans: " + MatchLog.ShortName(plan.ToString()));
            }

            BotAction action = plan.Actions[nextAction];
            nextAction++;
            expectedPosition = Predict(state, action);

            switch (action.Type)
            {
                case BotAction.Kind.External:
                    if (!UseExternal(action))
                    {
                        Debug.LogWarning($"[Bot] The game refused {action}");
                        currentPlan = null;
                        externalBlocked = true;
                        continue;
                    }
                    yield return WaitForBoardToSettle();
                    break;

                case BotAction.Kind.Move:
                    Figurine figure = FindFigurine(action.Figure);
                    bool stoppedMoving = false;
                    Figurine.FigurineHandler handler = moved => { if (moved == figure) { stoppedMoving = true; } };
                    Figurine.OnStopMoving += handler;
                    bool moved = figure != null && player.BotMoveFigure(figure, BotSnapshot.TileAt(action.Tile));
                    if (moved)
                    {
                        float startTime = Time.time;
                        yield return new WaitUntil(() => stoppedMoving || Time.time - startTime > MoveTimeout);
                    }
                    Figurine.OnStopMoving -= handler;
                    if (!moved)
                    {
                        Debug.LogWarning($"[Bot] The game refused {action}");
                        currentPlan = null;
                        moveBlocked = true;
                        continue;
                    }
                    yield return WaitForBoardToSettle();
                    break;

                case BotAction.Kind.Attack:
                    Figurine attacker = FindFigurine(action.Figure);
                    Figurine target = FindFigurine(action.Target);
                    if (attacker != null && target != null && player.BotAttack(attacker, target))
                    {
                        // A fight ends the turn by itself once it's over
                        float startTime = Time.time;
                        yield return new WaitUntil(() => !IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState) ||
                                                         Time.time - startTime > CombatTimeout);
                        yield break;
                    }
                    Debug.LogWarning($"[Bot] The game refused {action}");
                    yield return new WaitUntil(() => !SectionManager.IsInfirmaryAnimating);
                    PlayerUI.EndTurnOnServer();
                    yield break;

                default:
                    RememberPosition(plan.FinalPosition);
                    PlayerUI.EndTurnOnServer();
                    yield break;
            }
        }

        yield return new WaitUntil(() => !SectionManager.IsInfirmaryAnimating);
        if (IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState) && !IsGameOver()) { PlayerUI.EndTurnOnServer(); }
    }

    // The position the model expects after a move or External Move, or null for anything else
    private static string Predict(BotGameState state, BotAction action)
    {
        if (action.Figure == null) { return null; }
        BotGameState after = state.Clone();
        BotFigure figure = after.FindFigure(action.Figure.ObjectName);
        if (figure == null) { return null; }
        bool done;
        switch (action.Type)
        {
            case BotAction.Kind.Move:
                done = after.Move(figure, action.Tile);
                break;
            case BotAction.Kind.External:
                BotFigure target = action.Target != null ? after.FindFigure(action.Target.ObjectName) : null;
                done = after.UseExternal(figure, action.Slot, target, action.Tile, 0);
                break;
            default:
                return null;
        }
        return done ? BotPlanner.PositionKey(after) : null;
    }

    private void RememberPosition(string position)
    {
        if (position == null) { return; }
        recentPositions.Enqueue(position);
        while (recentPositions.Count > RememberedPositions) { recentPositions.Dequeue(); }
    }

    private bool UseExternal(BotAction action)
    {
        Figurine figure = FindFigurine(action.Figure);
        if (figure == null) { return false; }

        GameObject hitObject = null;
        if (action.Target != null)
        {
            Figurine target = FindFigurine(action.Target);
            if (target == null) { return false; }
            hitObject = target.gameObject;
        }
        else if (action.Tile >= 0)
        {
            hitObject = BotSnapshot.TileAt(action.Tile).gameObject;
        }

        return player.BotUseExternalMove(figure, action.Figure.Moves[action.Slot].Name, hitObject);
    }

    // Waits for knocked-out figures to reach the infirmary and the bench to shuffle down
    private IEnumerator WaitForBoardToSettle()
    {
        yield return new WaitForSeconds(PauseAfterAction);
        float startTime = Time.time;
        while (Time.time - startTime < MoveTimeout)
        {
            if (!SectionManager.IsInfirmaryAnimating && !AnyMoving()) { yield break; }
            yield return new WaitForSeconds(0.25f);
        }
    }

    private static bool AnyMoving()
    {
        foreach (Figurine figurine in FindObjectsByType<Figurine>(FindObjectsSortMode.None))
        {
            if (figurine.IsMoving) { return true; }
        }
        return false;
    }

    private static Figurine FindFigurine(BotFigure figure)
    {
        GameObject gameObject = GameObject.Find(figure.ObjectName);
        return gameObject != null ? gameObject.GetComponent<Figurine>() : null;
    }

    private static bool IsGameOver()
    {
        return !string.IsNullOrEmpty(Multiplayer_GameManager.Instance.gameWinner);
    }
    #endregion

    #region Combat
    private void BattleStarted(Multiplayer_Player attacker)
    {
        StartCoroutine(PickCombatMove(attacker));
    }

    private IEnumerator PickCombatMove(Multiplayer_Player attackingPlayer)
    {
        // Read the fight before anything changes, then wait a moment like a player reading
        // the battle screen. The bot never looks at the player's pick.
        BotGameState state = BotSnapshot.Capture();
        state.CanAttack = true;     // the fight has already used up the attack
        EnsurePlanner(state.Board);

        BotFigure attacker = attackingPlayer.playerBattleFigure != null ? state.FindFigure(attackingPlayer.playerBattleFigure.name) : null;
        BotFigure defender = attackingPlayer.enemyBattleFigure != null ? state.FindFigure(attackingPlayer.enemyBattleFigure.name) : null;

        // When the player attacks, the bot's turn comes next: get ready for each way the fight can go
        if (attacker != null && defender != null && attacker.Owner != player.playerID)
        {
            StopThinkingAhead();
            watching = StartCoroutine(ThinkAheadOfFight(state.Clone(), attacker.Index, defender.Index));
        }

        Task<(List<int> slots, double[] odds)> thinking = null;
        if (attacker != null && defender != null)
        {
            thinking = Task.Run(() =>
            {
                planner.BattleValue(state, attacker, defender, out (List<int> slots, double[] odds) mix);
                return mix;
            });
        }

        yield return new WaitForSeconds(UnityEngine.Random.Range(MinMovePickTime, MaxMovePickTime));
        if (thinking != null) { yield return new WaitUntil(() => thinking.IsCompleted); }

        // Set already when its figure can't fight
        if (player.combatMove != null || player.playerBattleFigure == null) { yield break; }

        int slot = -1;
        if (thinking != null && !thinking.IsFaulted && thinking.Result.slots != null)
        {
            (List<int> slots, double[] odds) mix = thinking.Result;
            slot = planner.PickSlot(mix);
            Debug.Log($"[Bot] Fight mix: {DescribeMix(player.playerBattleFigure, mix)} -> {MoveButtons[slot]}");
        }
        else
        {
            if (thinking != null && thinking.IsFaulted) { Debug.LogError($"[Bot] Fight planning failed: {thinking.Exception}"); }
            slot = RandomUsableSlot(player.playerBattleFigure);
        }

        if (slot < 0)
        {
            Debug.LogWarning($"[Bot] {player.playerBattleFigure.name} has no usable combat move");
            yield break;
        }

        FindFirstObjectByType<BattleUI>().SelectMoveForBot(player, MoveButtons[slot]);
    }

    private IEnumerator ThinkAheadOfFight(BotGameState state, int attacker, int defender)
    {
        yield return new WaitUntil(() => thinkingAhead == null || thinkingAhead.IsCompleted);
        ahead.Stop = false;
        thinkingAhead = Task.Run(() => ahead.ThinkAheadOfFight(state, attacker, defender));
    }

    private static string DescribeMix(Figurine figure, (List<int> slots, double[] odds) mix)
    {
        FigurineMove[] moves = { figure.move1, figure.move2, figure.move3 };
        List<string> parts = new List<string>();
        for (int i = 0; i < mix.slots.Count; i++) { parts.Add($"{moves[mix.slots[i]].moveName} {mix.odds[i]:P0}"); }
        return string.Join(", ", parts);
    }

    private static int RandomUsableSlot(Figurine figure)
    {
        FigurineMove[] moves = { figure.move1, figure.move2, figure.move3 };
        List<int> usable = new List<int>();
        for (int i = 0; i < moves.Length; i++)
        {
            if (figure.CanUseInFight(moves[i])) { usable.Add(i); }
        }
        return usable.Count == 0 ? -1 : usable[UnityEngine.Random.Range(0, usable.Count)];
    }

    private void MoveEffectStarted(FigurineEffect.MoveEffects moveEffect)
    {
        if ((int)Multiplayer_GameManager.Instance.MoveEffectState == player.playerID)
        {
            StartCoroutine(PickMoveEffectTile());
        }
    }

    // Pushback: send the enemy figure as far from the goal it's heading for as possible
    private IEnumerator PickMoveEffectTile()
    {
        yield return new WaitForSeconds(ThinkingTime);
        yield return new WaitUntil(() => !SectionManager.IsInfirmaryAnimating);

        Figurine pushed = player.enemyBattleFigure;
        List<Tile>[] reachable = pushed != null ? pushed.GetPossiblePositions() : null;
        if (reachable == null || reachable[0].Count == 0) { yield break; }

        EnsurePlanner(BotSnapshot.GetBoard());
        int pushedOwner = pushed.Team == "Player 1" ? 1 : 2;
        Tile best = reachable[0][0];
        int bestDistance = -1;
        foreach (Tile tile in reachable[0])
        {
            int distance = evaluator.DistanceToGoal(pushedOwner, BotSnapshot.IndexOf(tile));
            if (distance > bestDistance) { best = tile; bestDistance = distance; }
        }
        player.BotCompleteMoveEffect(best);
    }
    #endregion

    // Uses the player's own ID, so two bots can play each other
    private bool IsBotTurn(MultiplayerBattleState state)
    {
        return (int)state == player.playerID;
    }
}
