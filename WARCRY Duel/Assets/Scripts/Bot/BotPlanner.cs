using System;
using System.Collections.Generic;

namespace WarcryBot
{
    // One step of a turn: an External Move, a move, a fight, or ending the turn
    public sealed class BotAction
    {
        public enum Kind { External, Move, Attack, EndTurn }

        public Kind Type;
        public BotFigure Figure;        // who acts (the attacker, for a fight)
        public int Slot = -1;           // External Move slot
        public BotFigure Target;        // External Move target figure, or the figure attacked
        public int Tile = -1;           // move destination, or External Move tile

        public override string ToString()
        {
            switch (Type)
            {
                case Kind.External: return $"External {Figure.Moves[Slot].Name} by {Figure}" + (Target != null ? $" on {Target}" : "") + (Tile >= 0 ? $" at tile {Tile}" : "");
                case Kind.Move: return $"Move {Figure} to tile {Tile}";
                case Kind.Attack: return $"Attack {Target} with {Figure}";
                default: return "End turn";
            }
        }
    }

    public sealed class BotTurnPlan
    {
        public List<BotAction> Actions = new List<BotAction>();
        public double Score;
        public int TurnsTried;
        public string FinalPosition;    // PositionKey after the turn, when it ends without a fight

        public override string ToString()
        {
            return string.Join(", ", Actions.ConvertAll(a => a.ToString())) + $" (score {Score:0.0}, {TurnsTried} turns tried)";
        }
    }

    // Level 1: tries every legal whole turn in the model and plays the one whose result
    // scores best. A fight is valued as a guessing game: the opponent picks a move at the same
    // time, so the bot mixes its moves the way that does best against their best reply.
    public sealed class BotPlanner
    {
        private readonly int me;
        private readonly BotEvaluator evaluator;
        private readonly Random random;

        public BotPlanner(int player, BotEvaluator evaluator, int seed)
        {
            me = player;
            this.evaluator = evaluator;
            random = new Random(seed);
        }

        #region Whole turns
        // The best turn from here: an optional External Move before or after an optional
        // move, then a fight or the end of the turn
        public BotTurnPlan BestTurn(BotGameState start)
        {
            BotTurnPlan best = null;
            int tried = 0;

            // Passing is usually a losing habit, so a turn without a move costs something when a
            // move was possible; but it isn't forbidden, for when every move would hurt
            bool couldMove = false;
            foreach (var unused in MovesFrom(start)) { couldMove = true; break; }

            void Consider(List<BotAction> actions, double score, string finalPosition = null)
            {
                tried++;
                if (couldMove && !actions.Exists(a => a.Type == BotAction.Kind.Move)) { score -= evaluator.W.NoMove; }
                if (finalPosition != null && RecentPositions != null && RecentPositions.TryGetValue(finalPosition, out int times))
                {
                    score -= evaluator.W.Repeat * times;
                }
                score += random.NextDouble() * 0.01;      // breaks ties without favouring list order
                if (best == null || score > best.Score)
                {
                    best = new BotTurnPlan { Actions = new List<BotAction>(actions), Score = score, FinalPosition = finalPosition };
                }
            }

            // Ends the turn here, or starts each possible fight
            void Finish(BotGameState state, List<BotAction> actions)
            {
                BotGameState ended = state.Clone();
                ended.EndTurn();
                actions.Add(new BotAction { Type = BotAction.Kind.EndTurn });
                Consider(actions, evaluator.Evaluate(ended, me), PositionKey(ended));
                actions.RemoveAt(actions.Count - 1);

                foreach (BotAction attack in Attacks(state))
                {
                    double value = FightValue(state, state.Figures[attack.Figure.Index], state.Figures[attack.Target.Index], out _);
                    if (double.IsNaN(value)) { continue; }
                    actions.Add(attack);
                    Consider(actions, value);
                    actions.RemoveAt(actions.Count - 1);
                }
            }

            void AfterMove(BotGameState state, List<BotAction> actions, bool externalStillFree)
            {
                if (state.IsOver)
                {
                    Consider(actions, evaluator.Evaluate(state, me));
                    return;
                }
                Finish(state, actions);
                if (!externalStillFree) { return; }
                foreach ((BotAction external, BotGameState after) in Externals(state))
                {
                    actions.Add(external);
                    if (after.IsOver) { Consider(actions, evaluator.Evaluate(after, me)); }
                    else { Finish(after, actions); }
                    actions.RemoveAt(actions.Count - 1);
                }
            }

            void Moves(BotGameState state, List<BotAction> actions, bool externalStillFree)
            {
                AfterMove(state, actions, externalStillFree);       // no move
                foreach ((BotAction move, BotGameState after) in MovesFrom(state))
                {
                    actions.Add(move);
                    AfterMove(after, actions, externalStillFree);
                    actions.RemoveAt(actions.Count - 1);
                }
            }

            List<BotAction> path = new List<BotAction>();
            bool externalFree = !start.ExternalUsed;
            Moves(start, path, externalFree);
            if (externalFree)
            {
                foreach ((BotAction external, BotGameState after) in Externals(start))
                {
                    path.Add(external);
                    if (after.IsOver) { Consider(path, evaluator.Evaluate(after, me)); }
                    else { Moves(after, path, false); }
                    path.RemoveAt(path.Count - 1);
                }
            }

            best.TurnsTried = tried;
            return best;
        }

        // How many times each position recently ended one of the bot's turns (set by BotController)
        public Dictionary<string, int> RecentPositions;

        // Where every figure stands and how much health it has, and whose turn it is
        public static string PositionKey(BotGameState state)
        {
            System.Text.StringBuilder key = new System.Text.StringBuilder(state.Figures.Count * 8);
            key.Append(state.Turn).Append('|');
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed) { continue; }
                key.Append(figure.Index).Append(':').Append(figure.Tile).Append(':').Append(figure.Hp).Append(';');
            }
            return key.ToString();
        }

        private IEnumerable<(BotAction, BotGameState)> MovesFrom(BotGameState state)
        {
            if (state.MovementTurns < 1) { yield break; }
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != me) { continue; }
                foreach (int tile in state.PossiblePositions(figure))
                {
                    if (!state.CanMove(figure, tile)) { continue; }
                    BotGameState after = state.Clone();
                    after.Move(after.Figures[figure.Index], tile);
                    yield return (new BotAction { Type = BotAction.Kind.Move, Figure = figure, Tile = tile }, after);
                }
            }
        }

        private IEnumerable<BotAction> Attacks(BotGameState state)
        {
            if (!state.CanAttack) { yield break; }
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != me) { continue; }
                foreach (BotFigure target in state.Targets(figure))
                {
                    if (state.CanAttackWith(figure, target)) { yield return new BotAction { Type = BotAction.Kind.Attack, Figure = figure, Target = target }; }
                }
            }
        }

        // Every External Move the game would accept, with the state after it
        private IEnumerable<(BotAction, BotGameState)> Externals(BotGameState state)
        {
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != me) { continue; }
                for (int slot = 0; slot < 3; slot++)
                {
                    if (!state.CanUseExternal(figure, slot)) { continue; }

                    List<BotAction> options = new List<BotAction>();
                    switch (figure.Moves[slot].Id)
                    {
                        case MoveId.HeatSiphon:
                            options.Add(new BotAction { Type = BotAction.Kind.External, Figure = figure, Slot = slot });
                            break;
                        case MoveId.Fortification:
                            foreach (int tile in state.FortificationTiles(figure))
                            {
                                options.Add(new BotAction { Type = BotAction.Kind.External, Figure = figure, Slot = slot, Tile = tile });
                            }
                            break;
                        default:
                            foreach (BotFigure target in state.Figures)
                            {
                                if (target.Removed || target.Owner != me) { continue; }
                                options.Add(new BotAction { Type = BotAction.Kind.External, Figure = figure, Slot = slot, Target = target });
                            }
                            break;
                    }

                    foreach (BotAction option in options)
                    {
                        BotGameState after = state.Clone();
                        BotFigure target = option.Target != null ? after.Figures[option.Target.Index] : null;
                        // Cleansing Rose removes a random debuff in the game: plan for the first
                        if (after.UseExternal(after.Figures[figure.Index], slot, target, option.Tile, 0))
                        {
                            yield return (option, after);
                        }
                    }
                }
            }
        }
        #endregion

        #region Fights
        // The fight's value to the bot when both sides mix their moves as well as they can, and
        // the bot's mix over its usable move slots. NaN if either side has no usable move.
        public double FightValue(BotGameState state, BotFigure attacker, BotFigure defender, out (List<int> slots, double[] odds) myMix)
        {
            myMix = (null, null);
            List<int> attackerSlots = state.UsableFightMoves(attacker);
            List<int> defenderSlots = state.UsableFightMoves(defender);
            if (attackerSlots.Count == 0 || defenderSlots.Count == 0) { return double.NaN; }

            bool iAttack = attacker.Owner == me;
            List<int> mySlots = iAttack ? attackerSlots : defenderSlots;
            List<int> theirSlots = iAttack ? defenderSlots : attackerSlots;

            // payoff[mine, theirs], from the bot's side
            double[,] payoff = new double[mySlots.Count, theirSlots.Count];
            for (int i = 0; i < mySlots.Count; i++)
            {
                for (int j = 0; j < theirSlots.Count; j++)
                {
                    BotGameState after = state.Clone();
                    int attackerSlot = iAttack ? mySlots[i] : theirSlots[j];
                    int defenderSlot = iAttack ? theirSlots[j] : mySlots[i];
                    if (!after.Fight(after.Figures[attacker.Index], after.Figures[defender.Index], attackerSlot, defenderSlot, evaluator.PushAway))
                    {
                        return double.NaN;
                    }
                    payoff[i, j] = evaluator.Evaluate(after, me);
                }
            }

            double[] odds = SolveZeroSum(payoff, out double value);
            myMix = (mySlots, odds);
            return value;
        }

        // The row player's best mix in a zero-sum game, and what it guarantees, by fictitious play
        // (each side keeps answering the other's history of picks). Plenty for a 3 by 3 game.
        public static double[] SolveZeroSum(double[,] payoff, out double value)
        {
            int rows = payoff.GetLength(0), columns = payoff.GetLength(1);
            double[] rowTotals = new double[rows];      // each row's total payoff against the columns picked so far
            double[] columnTotals = new double[columns];
            int[] rowCounts = new int[rows];
            const int Rounds = 2000;

            int row = 0;
            for (int round = 0; round < Rounds; round++)
            {
                rowCounts[row]++;
                for (int c = 0; c < columns; c++) { columnTotals[c] += payoff[row, c]; }

                int column = 0;
                for (int c = 1; c < columns; c++) { if (columnTotals[c] < columnTotals[column]) { column = c; } }
                for (int r = 0; r < rows; r++) { rowTotals[r] += payoff[r, column]; }

                row = 0;
                for (int r = 1; r < rows; r++) { if (rowTotals[r] > rowTotals[row]) { row = r; } }
            }

            double[] odds = new double[rows];
            for (int r = 0; r < rows; r++) { odds[r] = (double)rowCounts[r] / Rounds; }

            // What this mix guarantees: its result against the opponent's best answer
            value = double.MaxValue;
            for (int c = 0; c < columns; c++)
            {
                double total = 0;
                for (int r = 0; r < rows; r++) { total += odds[r] * payoff[r, c]; }
                value = Math.Min(value, total);
            }
            return odds;
        }

        // Picks a slot from a mix
        public int PickSlot((List<int> slots, double[] odds) mix)
        {
            double roll = random.NextDouble();
            for (int i = 0; i < mix.slots.Count; i++)
            {
                roll -= mix.odds[i];
                if (roll <= 0) { return mix.slots[i]; }
            }
            return mix.slots[mix.slots.Count - 1];
        }
        #endregion
    }
}
