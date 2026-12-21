using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

using UnityEngine;

namespace WarcryBot
{
    // Checks the bot's model against the real game. In an offline match it takes over both
    // sides, plays random legal actions through the same server-side calls the bot uses, and
    // after each one compares what the model predicted with what the real game did.
    // Development only: start it from the editor with BotModelCheck.Run(...).
    public class BotModelCheck : MonoBehaviour
    {
        private string prefix = "BOTCHECK";
        private int maxTurns = 30;
        private float settleTime = 4.5f;
        private System.Random random;

        private Multiplayer_GameManager gameManager;
        private readonly List<int> pushChoices = new List<int>();
        private bool recordPushes;

        private int steps, mismatchedSteps, legalMoveMismatches;
        private readonly Dictionary<string, int> stepsByKind = new Dictionary<string, int>();
        private readonly Dictionary<string, int> mismatchesByKind = new Dictionary<string, int>();

        private static readonly string[] MoveButtons = { "Move1Button", "Move2Button", "Move3Button" };
        private static readonly FieldInfo isMovingField = typeof(Figurine).GetField("isMoving", BindingFlags.Instance | BindingFlags.NonPublic);
        private static readonly MethodInfo useExternalMoveMethod = typeof(MoveManager).GetMethod("UseExternalMove", BindingFlags.Instance | BindingFlags.NonPublic);

        public static BotModelCheck Run(int maxTurns, float timeScale, int seed, string logPrefix)
        {
            GameObject host = new GameObject("Bot Model Check");
            BotModelCheck check = host.AddComponent<BotModelCheck>();
            check.maxTurns = maxTurns;
            check.prefix = logPrefix;
            check.random = new System.Random(seed);
            Time.timeScale = timeScale;
            return check;
        }

        private void Start()
        {
            gameManager = Multiplayer_GameManager.Instance;
            Multiplayer_GameManager.OnInitiateMoveEffect += MoveEffectStarted;
            StartCoroutine(Play());
        }

        private void OnDestroy()
        {
            Multiplayer_GameManager.OnInitiateMoveEffect -= MoveEffectStarted;
            Time.timeScale = 1f;
        }

        private void Log(string message) { Debug.Log(prefix + " " + message); }

        private Multiplayer_Player PlayerFor(int id) { return id == 1 ? gameManager.player1 : gameManager.player2; }

        #region Main loop
        private IEnumerator Play()
        {
            // Take over both seats: no BotController, and both players accept the bot's calls
            foreach (BotController controller in FindObjectsByType<BotController>(FindObjectsSortMode.None)) { Destroy(controller); }
            gameManager.player1.IsBot = true;
            gameManager.player2.IsBot = true;
            Log($"START seed turns={maxTurns}");

            int lastTurnNumber = -1;
            bool movedThisTurn = false, externalTriedThisTurn = false;

            while (true)
            {
                yield return Settle();

                BotGameState state = null;
                try { state = BotSnapshot.Capture(); }
                catch (Exception e) { Log("EXCEPTION capture " + e); yield break; }

                if (state.IsOver || state.TurnNumber > maxTurns) { break; }
                if (state.TurnNumber != lastTurnNumber)
                {
                    lastTurnNumber = state.TurnNumber;
                    movedThisTurn = false;
                    externalTriedThisTurn = false;
                }

                // External Move (sometimes), then a move, then maybe a fight, else End Turn
                if (!externalTriedThisTurn && !state.ExternalUsed && random.NextDouble() < 0.5)
                {
                    externalTriedThisTurn = true;
                    ExternalAction external = PickExternal(state);
                    if (external != null) { yield return DoExternal(state, external); continue; }
                }

                if (!movedThisTurn && state.MovementTurns >= 1 && random.NextDouble() < 0.9)
                {
                    movedThisTurn = true;
                    List<(BotFigure, int)> moves = LegalMoves(state);
                    if (moves.Count > 0) { yield return DoMove(state, PickMove(state, moves)); continue; }
                }

                List<(BotFigure, BotFigure)> attacks = LegalAttacks(state);
                if (attacks.Count > 0 && random.NextDouble() < 0.95)
                {
                    yield return DoFight(state, attacks[random.Next(attacks.Count)]);
                    continue;
                }

                yield return DoEndTurn(state);
            }

            Log($"SUMMARY steps={steps} mismatchedSteps={mismatchedSteps} legalMoveMismatches={legalMoveMismatches}");
            foreach (KeyValuePair<string, int> pair in stepsByKind)
            {
                mismatchesByKind.TryGetValue(pair.Key, out int bad);
                Log($"SUMMARY {pair.Key}: {pair.Value} steps, {bad} mismatched");
            }
            Log("DONE");
            Destroy(gameObject);
        }

        // Waits until nothing has changed for settleTime and nothing is moving or pending
        private IEnumerator Settle()
        {
            string last = null;
            float stableSince = Time.time;
            float start = Time.time;
            while (Time.time - start < 120f)
            {
                yield return new WaitForSeconds(0.25f);
                string now;
                try { now = Signature(); }
                catch (Exception) { now = Guid.NewGuid().ToString(); }
                if (now != last || IsBusy())
                {
                    last = now;
                    stableSince = Time.time;
                    continue;
                }
                if (Time.time - stableSince >= settleTime) { yield break; }
            }
            Log("WARN settle timed out");
        }

        private string Signature()
        {
            BotGameState state = BotSnapshot.Capture();
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            text.Append(state.Turn).Append(state.TurnNumber).Append(state.MovementTurns).Append(state.Winner).Append(state.ExternalUsed);
            text.Append(state.PlayerMoveEffects[1]).Append('|').Append(state.PlayerMoveEffects[2]).Append('|').Append(state.PendingDefeated.Count);
            foreach (BotFigure figure in state.Figures)
            {
                text.Append(figure.ObjectName).Append(figure.Tile).Append(',').Append(figure.Hp).Append(figure.Defeated)
                    .Append(figure.Buffs).Append('/').Append(figure.Debuffs).Append(figure.Incoming).Append(';');
            }
            return text.ToString();
        }

        private bool IsBusy()
        {
            if (gameManager.MoveEffectState != Multiplayer_GameManager.MoveEffectStateEnum.INACTIVE || gameManager.waitingForCompletedMoveEffect) { return true; }
            if (SectionManager.IsInfirmaryAnimating) { return true; }
            if (gameManager.player1.combatMove != null || gameManager.player2.combatMove != null) { return true; }
            foreach (Figurine figurine in FindObjectsByType<Figurine>(FindObjectsSortMode.None))
            {
                if (figurine.enabled && isMovingField != null && (bool)isMovingField.GetValue(figurine)) { return true; }
            }
            return false;
        }

        private void Compare(string kind, string description, BotGameState predicted)
        {
            steps++;
            stepsByKind[kind] = stepsByKind.TryGetValue(kind, out int count) ? count + 1 : 1;

            List<string> diffs;
            try { diffs = BotSnapshot.Diff(predicted, BotSnapshot.Capture()); }
            catch (Exception e) { diffs = new List<string> { "EXCEPTION in diff " + e.Message }; }

            if (diffs.Count == 0)
            {
                Log($"OK {kind}: {description}");
                return;
            }
            mismatchedSteps++;
            mismatchesByKind[kind] = mismatchesByKind.TryGetValue(kind, out int bad) ? bad + 1 : 1;
            Log($"MISMATCH {kind}: {description}");
            for (int i = 0; i < diffs.Count && i < 15; i++) { Log("  " + diffs[i]); }
        }
        #endregion

        #region Moves
        private List<(BotFigure, int)> LegalMoves(BotGameState state)
        {
            List<(BotFigure, int)> moves = new List<(BotFigure, int)>();
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != state.Turn) { continue; }
                if (state.Board.NameHasInfirmary[figure.Tile] || BotGameState.IsWaiting(figure)) { continue; }

                List<int> modelTiles = state.PossiblePositions(figure);
                CheckLegalMoves(state, figure, modelTiles);
                foreach (int tile in modelTiles) { moves.Add((figure, tile)); }
            }
            return moves;
        }

        // Mostly heads for the nearest enemy, so fights happen; rarely takes the goal, so games last
        private (BotFigure, int) PickMove(BotGameState state, List<(BotFigure, int)> moves)
        {
            int enemyGoal = state.Turn == 1 ? state.Board.Player2Goal : state.Board.Player1Goal;
            List<(BotFigure, int)> pool = new List<(BotFigure, int)>();
            foreach ((BotFigure, int) move in moves)
            {
                if (move.Item2 != enemyGoal || random.NextDouble() < 0.05) { pool.Add(move); }
            }
            if (pool.Count == 0) { pool = moves; }
            if (random.NextDouble() < 0.3) { return pool[random.Next(pool.Count)]; }

            int best = int.MaxValue;
            List<(BotFigure, int)> closest = new List<(BotFigure, int)>();
            foreach ((BotFigure, int) move in pool)
            {
                int distance = DistanceToEnemy(state, move.Item2, move.Item1.Owner);
                if (distance < best) { best = distance; closest.Clear(); }
                if (distance == best) { closest.Add(move); }
            }
            return closest[random.Next(closest.Count)];
        }

        private static int DistanceToEnemy(BotGameState state, int start, int owner)
        {
            Dictionary<int, int> distance = new Dictionary<int, int> { { start, 0 } };
            Queue<int> queue = new Queue<int>();
            queue.Enqueue(start);
            while (queue.Count > 0)
            {
                int tile = queue.Dequeue();
                foreach (BotFigure figure in state.Figures)
                {
                    if (!figure.Removed && figure.Owner != owner && figure.Tile == tile && !state.Board.ParentHasBench[tile]) { return distance[tile]; }
                }
                foreach (int next in state.Board.Adjacent[tile])
                {
                    if (distance.ContainsKey(next)) { continue; }
                    distance[next] = distance[tile] + 1;
                    queue.Enqueue(next);
                }
            }
            return 1000;
        }

        // The model's reachable tiles must be exactly the real game's
        private void CheckLegalMoves(BotGameState state, BotFigure figure, List<int> modelTiles)
        {
            Figurine figurine = GameObject.Find(figure.ObjectName).GetComponent<Figurine>();
            List<Tile>[] levels = figurine.GetPossiblePositions();
            HashSet<int> real = new HashSet<int>();
            if (levels != null)
            {
                foreach (List<Tile> level in levels) { foreach (Tile tile in level) { real.Add(BotSnapshot.IndexOf(tile)); } }
            }
            HashSet<int> model = new HashSet<int>(modelTiles);
            if (!real.SetEquals(model))
            {
                legalMoveMismatches++;
                Log($"MISMATCH legal moves for {figure.ObjectName}: model [{Describe(state, model)}] vs game [{Describe(state, real)}]");
            }
        }

        private static string Describe(BotGameState state, IEnumerable<int> tiles)
        {
            List<string> names = new List<string>();
            foreach (int tile in tiles) { names.Add(state.Board.Describe(tile)); }
            names.Sort(string.CompareOrdinal);
            return string.Join(", ", names);
        }

        private IEnumerator DoMove(BotGameState state, (BotFigure figure, int tile) move)
        {
            BotGameState predicted = state.Clone();
            BotFigure figure = predicted.Figures[move.figure.Index];
            string description = $"{figure.ObjectName} {state.Board.Describe(figure.Tile)} -> {state.Board.Describe(move.tile)}";
            bool modelOk = predicted.Move(figure, move.tile);

            Figurine figurine = GameObject.Find(figure.ObjectName).GetComponent<Figurine>();
            bool gameOk = PlayerFor(state.Turn).BotMoveFigure(figurine, BotSnapshot.TileAt(move.tile));
            if (modelOk != gameOk) { Log($"MISMATCH move accepted: model {modelOk} vs game {gameOk} ({description})"); }

            yield return Settle();
            Compare("move", description, predicted);
        }
        #endregion

        #region Fights
        private List<(BotFigure, BotFigure)> LegalAttacks(BotGameState state)
        {
            List<(BotFigure, BotFigure)> attacks = new List<(BotFigure, BotFigure)>();
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != state.Turn || state.Board.ParentHasBench[figure.Tile]) { continue; }
                foreach (BotFigure target in state.Targets(figure))
                {
                    if (state.CanAttackWith(figure, target)) { attacks.Add((figure, target)); }
                }
            }
            return attacks;
        }

        private IEnumerator DoFight(BotGameState state, (BotFigure attacker, BotFigure defender) attack)
        {
            List<int> attackerMoves = state.UsableFightMoves(attack.attacker);
            List<int> defenderMoves = state.UsableFightMoves(attack.defender);
            int attackerSlot = attackerMoves[random.Next(attackerMoves.Count)];
            int defenderSlot = defenderMoves[random.Next(defenderMoves.Count)];
            string description = $"{attack.attacker.ObjectName} ({attack.attacker.Moves[attackerSlot].Name}) vs " +
                                 $"{attack.defender.ObjectName} ({attack.defender.Moves[defenderSlot].Name})";

            pushChoices.Clear();
            recordPushes = true;

            Multiplayer_Player attackerPlayer = PlayerFor(attack.attacker.Owner);
            Multiplayer_Player defenderPlayer = PlayerFor(attack.defender.Owner);
            Figurine attackerFigurine = GameObject.Find(attack.attacker.ObjectName).GetComponent<Figurine>();
            Figurine defenderFigurine = GameObject.Find(attack.defender.ObjectName).GetComponent<Figurine>();
            Multiplayer_GameManager.MultiplayerBattleState turnState = gameManager.GameBattleState;

            if (!attackerPlayer.BotAttack(attackerFigurine, defenderFigurine))
            {
                Log($"MISMATCH attack refused by the game: {description}");
                recordPushes = false;
                yield break;
            }

            yield return new WaitForSeconds(1f);
            BattleUI battleUI = FindFirstObjectByType<BattleUI>();
            battleUI.SelectMoveForBot(attackerPlayer, MoveButtons[attackerSlot]);
            battleUI.SelectMoveForBot(defenderPlayer, MoveButtons[defenderSlot]);

            float start = Time.time;
            while (gameManager.GameBattleState == turnState && Time.time - start < 90f) { yield return null; }
            yield return Settle();
            recordPushes = false;

            // Replay the real game's Pushback picks into the model, in order
            int nextPush = 0;
            PushChooser chooser = (model, pushed, options, chooserPlayer) =>
            {
                if (nextPush < pushChoices.Count) { return pushChoices[nextPush++]; }
                Log("  model asked for a Pushback the game didn't do");
                return options[0];
            };

            BotGameState predicted = state.Clone();
            bool ok = predicted.Fight(predicted.Figures[attack.attacker.Index], predicted.Figures[attack.defender.Index], attackerSlot, defenderSlot, chooser);
            if (!ok) { Log("  model refused the fight"); }
            if (nextPush < pushChoices.Count) { Log($"  game did {pushChoices.Count} Pushback(s), model used {nextPush}"); }
            Compare("fight", description, predicted);
        }

        private void MoveEffectStarted(FigurineEffect.MoveEffects effect)
        {
            if (effect == FigurineEffect.MoveEffects.Pushback && recordPushes) { StartCoroutine(PickPushTile()); }
        }

        private IEnumerator PickPushTile()
        {
            yield return new WaitForSeconds(0.5f);
            while (SectionManager.IsInfirmaryAnimating) { yield return null; }
            Multiplayer_Player chooser = gameManager.MoveEffectState == Multiplayer_GameManager.MoveEffectStateEnum.PLAYERONE
                ? gameManager.player1 : gameManager.player2;
            List<Tile>[] positions = chooser.enemyBattleFigure != null ? chooser.enemyBattleFigure.GetPossiblePositions() : null;
            if (positions == null || positions[0].Count == 0) { Log("  game offered no Pushback tile"); yield break; }

            Tile tile = positions[0][random.Next(positions[0].Count)];
            pushChoices.Add(BotSnapshot.IndexOf(tile));
            chooser.BotCompleteMoveEffect(tile);
        }
        #endregion

        #region External Moves
        private sealed class ExternalAction
        {
            public BotFigure Figure;
            public int Slot;
            public BotFigure Target;
            public int Tile = -1;
        }

        private ExternalAction PickExternal(BotGameState state)
        {
            List<ExternalAction> actions = new List<ExternalAction>();
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != state.Turn) { continue; }
                for (int slot = 0; slot < 3; slot++)
                {
                    if (!state.CanUseExternal(figure, slot)) { continue; }
                    switch (figure.Moves[slot].Id)
                    {
                        case MoveId.HeatSiphon:
                            actions.Add(new ExternalAction { Figure = figure, Slot = slot });
                            break;
                        case MoveId.Fortification:
                            foreach (int tile in state.FortificationTiles(figure)) { actions.Add(new ExternalAction { Figure = figure, Slot = slot, Tile = tile }); }
                            break;
                        default:
                            foreach (BotFigure target in state.Figures)
                            {
                                if (!target.Removed && target.Owner == figure.Owner) { actions.Add(new ExternalAction { Figure = figure, Slot = slot, Target = target }); }
                            }
                            break;
                    }
                }
            }
            if (actions.Count == 0) { return null; }

            // Mostly ones the model accepts; sometimes any, to check the game cancels the same ones
            List<ExternalAction> accepted = new List<ExternalAction>();
            foreach (ExternalAction action in actions)
            {
                BotGameState trial = state.Clone();
                BotFigure target = action.Target != null ? trial.Figures[action.Target.Index] : null;
                if (trial.UseExternal(trial.Figures[action.Figure.Index], action.Slot, target, action.Tile, 0)) { accepted.Add(action); }
            }
            if (accepted.Count > 0 && random.NextDouble() < 0.8) { return accepted[random.Next(accepted.Count)]; }
            return actions[random.Next(actions.Count)];
        }

        private IEnumerator DoExternal(BotGameState state, ExternalAction action)
        {
            string moveName = action.Figure.Moves[action.Slot].Name;
            string description = $"{action.Figure.ObjectName} {moveName}" +
                                 (action.Target != null ? " on " + action.Target.ObjectName : "") +
                                 (action.Tile >= 0 ? " at " + state.Board.Describe(action.Tile) : "");

            Multiplayer_Player player = PlayerFor(state.Turn);
            player.selectedFigurine = GameObject.Find(action.Figure.ObjectName).GetComponent<Figurine>();
            useExternalMoveMethod.Invoke(player.GetComponent<MoveManager>(), new object[] { moveName });

            yield return new WaitForSeconds(0.5f);
            if (action.Figure.Moves[action.Slot].Id != MoveId.HeatSiphon && player.activeExternalMove == moveName)
            {
                GameObject hit = action.Target != null ? GameObject.Find(action.Target.ObjectName) : BotSnapshot.TileAt(action.Tile).gameObject;
                player.CompleteExternalMove(hit);
            }
            yield return Settle();

            // Cleansing Rose removes a random debuff: find out which one the game picked
            int debuffChoice = 0;
            if (action.Figure.Moves[action.Slot].Id == MoveId.CleansingRose && action.Target != null)
            {
                BotGameState after = BotSnapshot.Capture();
                BotFigure targetAfter = after.FindFigure(action.Target.ObjectName);
                for (int i = 0; targetAfter != null && i < action.Target.Debuffs.Count; i++)
                {
                    if (!targetAfter.Debuffs.ContainsKey(action.Target.Debuffs.KeyAt(i))) { debuffChoice = i; break; }
                }
            }

            BotGameState predicted = state.Clone();
            BotFigure figure = predicted.Figures[action.Figure.Index];
            BotFigure target = action.Target != null ? predicted.Figures[action.Target.Index] : null;
            bool ok = predicted.UseExternal(figure, action.Slot, target, action.Tile, debuffChoice);
            Compare("external", description + (ok ? "" : " (model: cancelled)"), predicted);
        }
        #endregion

        private IEnumerator DoEndTurn(BotGameState state)
        {
            BotGameState predicted = state.Clone();
            predicted.EndTurn();
            PlayerUI.EndTurnOnServer();
            yield return Settle();
            Compare("endTurn", $"P{state.Turn} ends turn {state.TurnNumber}", predicted);
        }
    }
}
