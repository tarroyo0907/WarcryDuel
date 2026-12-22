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
        public int Searched;            // how many of them got the opponent's reply played out
        public long Milliseconds;
        public string FinalPosition;    // PositionKey after the turn, when it ends without a fight

        public override string ToString()
        {
            return string.Join(", ", Actions.ConvertAll(a => a.ToString())) + $" (score {Score:0.0}, {TurnsTried} turns tried, {Searched} searched, {Milliseconds} ms)";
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
        // How far ahead the bot looks: 1 scores each of its turns as it ends; 2 also plays out
        // the opponent's best reply to each of its most promising turns
        // How far ahead the bot looks: 1 scores each of its turns as it ends; 2 also plays out
        // the opponent's best reply; 3 also plays the bot's own best answer to the opponent's
        // most promising replies, so it sees that it can hit back after being hit.
        public int Depth = 3;
        public int Beam = 16;               // how many of its own turns get the reply search
        public int DeepBeam = 6;            // how many of the best of those get the third step
        public int ReplyBeam = 3;           // the opponent replies tried in the third step
        public int GoalReplies = 4;         // plus up to this many that threaten the bot's goal, however they look (0: off)
        public int TimeBudgetMs = 3000;     // stop searching after this, keeping the best so far
        public bool VariedBeam = true;      // look deeper at turns that move different figures, not only the top scores
        public bool RepeatByFormation = true;   // what counts as repeating: the bot's units on the same tiles (false: the whole position, health included)

        // One whole turn the bot could play, and where it leads
        private sealed class Candidate
        {
            public List<BotAction> Actions;
            public double Static;               // the position's score as the turn ends (a fight: its mixed value)
            public BotGameState End;            // the position after the turn, when it has no fight
            public BotGameState BeforeFight;    // the position the fight starts from
            public int Attacker = -1, Defender = -1;
            public bool HasMove;
            public string FinalPosition;
            public int Mover = -1;              // which figure moves, if any
            public bool IsFight { get { return Attacker >= 0; } }
        }

        // Every legal whole turn from here: an optional External Move before or after an
        // optional move, then a fight or the end of the turn
        // With keep false it only tracks the best score (bestStatic), which is all the
        // opponent's reply search needs.
        private List<Candidate> Collect(BotGameState start, bool keep, out double bestStatic)
        {
            return Collect(start, keep, !keep, out bestStatic);
        }

        // estimateFights: reuse fight results as described below, for searches that only need
        // a good estimate (the opponent's replies, and the bot's answers to them)
        private List<Candidate> Collect(BotGameState start, bool keep, bool estimateFights, out double bestStatic)
        {
            List<Candidate> candidates = keep ? new List<Candidate>() : null;
            double best = double.MinValue;

            // The opponent's reply search only needs a good estimate, and most of its fights repeat
            // with only some other figure moved. A fight between the same two figures, in the same
            // places and condition, is taken to be worth the same amount more (or less) than ending
            // the turn as it was the first time; only a fight not seen yet gets played out.
            Dictionary<long, double> fightGain = estimateFights ? new Dictionary<long, double>() : null;

            void Add(List<BotAction> actions, double value, BotGameState end, BotGameState beforeFight = null, BotAction attack = null)
            {
                if (value > best) { best = value; }
                if (!keep) { return; }
                candidates.Add(new Candidate
                {
                    Actions = new List<BotAction>(actions),
                    Static = value,
                    End = end,
                    BeforeFight = beforeFight,
                    Attacker = attack != null ? attack.Figure.Index : -1,
                    Defender = attack != null ? attack.Target.Index : -1,
                    HasMove = actions.Exists(a => a.Type == BotAction.Kind.Move),
                    FinalPosition = end != null && !end.IsOver ? (RepeatByFormation ? FormationKey(end, me) : PositionKey(end)) : null,
                    Mover = MoverOf(actions),
                });
            }

            void Finish(BotGameState state, List<BotAction> actions)
            {
                BotGameState ended = state.Clone();
                ended.EndTurn();
                double endValue = evaluator.Evaluate(ended, me);
                actions.Add(new BotAction { Type = BotAction.Kind.EndTurn });
                Add(actions, endValue, ended);
                actions.RemoveAt(actions.Count - 1);

                foreach (BotAction attack in Attacks(state))
                {
                    BotFigure attacker = state.Figures[attack.Figure.Index], defender = state.Figures[attack.Target.Index];
                    double value;
                    if (fightGain == null)
                    {
                        value = FightValue(state, attacker, defender, out _);
                    }
                    else
                    {
                        long key = FightKey(state, attacker, defender);
                        if (fightGain.TryGetValue(key, out double gain)) { value = endValue + gain; }
                        else
                        {
                            value = FightValue(state, attacker, defender, out _);
                            fightGain[key] = value - endValue;
                        }
                    }
                    if (double.IsNaN(value)) { continue; }
                    actions.Add(attack);
                    Add(actions, value, null, state, attack);
                    actions.RemoveAt(actions.Count - 1);
                }
            }

            void AfterMove(BotGameState state, List<BotAction> actions, bool externalStillFree)
            {
                if (state.IsOver)
                {
                    Add(actions, evaluator.Evaluate(state, me), state);
                    return;
                }
                Finish(state, actions);
                if (!externalStillFree) { return; }
                foreach ((BotAction external, BotGameState after) in Externals(state))
                {
                    actions.Add(external);
                    if (after.IsOver) { Add(actions, evaluator.Evaluate(after, me), after); }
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
                    if (after.IsOver) { Add(path, evaluator.Evaluate(after, me), after); }
                    else { Moves(after, path, false); }
                    path.RemoveAt(path.Count - 1);
                }
            }
            bestStatic = best;
            return candidates;
        }

        // Passing is usually a losing habit, so a turn without a move costs something when a
        // move was possible (but isn't forbidden), and so does ending where it recently ended
        private double Penalties(Candidate candidate, bool couldMove)
        {
            double penalty = 0;
            if (couldMove && !candidate.HasMove) { penalty += evaluator.W.NoMove; }
            if (candidate.FinalPosition != null && RecentPositions != null && RecentPositions.TryGetValue(candidate.FinalPosition, out int times))
            {
                penalty += evaluator.W.Repeat * times;
            }
            return penalty;
        }

        // The bot's turn for this position, looking as far ahead as Depth says
        // The third step gives up on a candidate it can't finish in time (all but the first,
        // which always finishes), rather than judge it on half its replies
        private System.Diagnostics.Stopwatch searchClock;
        private bool Late() { return searchClock != null && searchClock.ElapsedMilliseconds > TimeBudgetMs; }

        public BotTurnPlan BestTurn(BotGameState start)
        {
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            searchClock = clock;
            List<Candidate> candidates = Collect(start, true, out _);
            bool couldMove = candidates.Exists(c => c.HasMove);

            // A turn that wins right now is always the one to play, the shortest if there are several
            Candidate win = null;
            foreach (Candidate candidate in candidates)
            {
                if (candidate.End == null || candidate.End.Winner != me) { continue; }
                if (win == null || candidate.Actions.Count < win.Actions.Count) { win = candidate; }
            }
            if (win != null) { return Plan(win, win.Static, candidates.Count, 0, clock.ElapsedMilliseconds); }

            // Ranked by how they look as the turn ends
            List<(Candidate candidate, double score)> ranked = new List<(Candidate, double)>();
            foreach (Candidate candidate in candidates)
            {
                ranked.Add((candidate, candidate.Static - Penalties(candidate, couldMove) + random.NextDouble() * 0.01));
            }
            ranked.Sort((x, y) => y.score.CompareTo(x.score));
            if (VariedBeam) { Vary(ranked, Beam, r => r.candidate.Mover); }

            Candidate best = ranked[0].candidate;
            double bestScore = ranked[0].score;
            int searched = 0;

            if (Depth >= 2)
            {
                // The opponent replies with whatever scores best for them as their turn ends.
                // Each candidate is searched on its own, so they share out over the CPU cores;
                // once time runs out the rest are skipped (the best-looking one always gets done).
                BotPlanner opponent = new BotPlanner(BotGameState.Other(me), evaluator, random.Next());
                int count = Math.Min(Beam, ranked.Count);
                double[] values = new double[count];
                double[] jitter = new double[count];
                (List<int> slots, double[] odds)[] mixes = new (List<int>, double[])[count];
                for (int i = 0; i < count; i++) { values[i] = double.NaN; jitter[i] = random.NextDouble() * 0.01; }
                // With a third step to come, this one keeps to the first 40% of the time
                long replyBudget = Depth >= 3 ? TimeBudgetMs * 2 / 5 : TimeBudgetMs;
                System.Threading.Tasks.Parallel.For(0, count, i =>
                {
                    if (i > 0 && clock.ElapsedMilliseconds > replyBudget) { return; }
                    Candidate candidate = ranked[i].candidate;
                    if (candidate.IsFight)
                    {
                        values[i] = FightValue(candidate.BeforeFight, candidate.BeforeFight.Figures[candidate.Attacker], candidate.BeforeFight.Figures[candidate.Defender], state => AfterReply(state, opponent), out var mix);
                        mixes[i] = mix;
                    }
                    else
                    {
                        values[i] = AfterReply(candidate.End, opponent);
                    }
                });

                if (Depth >= 3)
                {
                    // The best few so far, judged again after the bot's own answer to each of the
                    // opponent's most promising replies; only these compete for the final pick
                    List<int> order = new List<int>();
                    for (int i = 0; i < count; i++) { if (!double.IsNaN(values[i])) { order.Add(i); } }
                    order.Sort((x, y) => (values[y] - Penalties(ranked[y].candidate, couldMove)).CompareTo(values[x] - Penalties(ranked[x].candidate, couldMove)));
                    if (VariedBeam) { Vary(order, DeepBeam, i => ranked[i].candidate.Mover); }
                    int deepCount = Math.Min(DeepBeam, order.Count);
                    double[] deep = new double[deepCount];
                    for (int k = 0; k < deepCount; k++) { deep[k] = double.NaN; }
                    System.Threading.Tasks.Parallel.For(0, deepCount, k =>
                    {
                        if (k > 0 && clock.ElapsedMilliseconds > TimeBudgetMs) { return; }
                        int i = order[k];
                        Candidate candidate = ranked[i].candidate;
                        bool mustFinish = k == 0;
                        deep[k] = candidate.IsFight ? DeepFight(candidate, mixes[i], opponent, mustFinish) : AfterReplyAndAnswer(candidate.End, opponent, mustFinish);
                    });

                    bool anyDeep = false;
                    for (int k = 0; k < deepCount; k++) { if (!double.IsNaN(deep[k])) { anyDeep = true; } }
                    if (anyDeep)
                    {
                        bestScore = double.MinValue;
                        for (int k = 0; k < deepCount; k++)
                        {
                            if (double.IsNaN(deep[k])) { continue; }
                            searched++;
                            int i = order[k];
                            double value = deep[k] - Penalties(ranked[i].candidate, couldMove) + jitter[i];
                            if (value > bestScore) { best = ranked[i].candidate; bestScore = value; }
                        }
                        if (GoalReplies > 0 && Losing(bestScore)) { FindEscape(ranked, order, deepCount, mixes, opponent, clock, couldMove, ref best, ref bestScore, ref searched); }
                        return Plan(best, bestScore, candidates.Count, searched, clock.ElapsedMilliseconds);
                    }
                }

                bestScore = double.MinValue;
                for (int i = 0; i < count; i++)
                {
                    if (double.IsNaN(values[i])) { continue; }
                    searched++;
                    double value = values[i] - Penalties(ranked[i].candidate, couldMove) + jitter[i];
                    if (value > bestScore) { best = ranked[i].candidate; bestScore = value; }
                }
                if (searched == 0) { best = ranked[0].candidate; bestScore = ranked[0].score; }
            }

            return Plan(best, bestScore, candidates.Count, searched, clock.ElapsedMilliseconds);
        }

        // Every turn looked at so far loses, so the rest get a look too, until one doesn't or time runs out
        private void FindEscape(List<(Candidate candidate, double score)> ranked, List<int> order, int from, (List<int> slots, double[] odds)[] mixes,
                                BotPlanner opponent, System.Diagnostics.Stopwatch clock, bool couldMove, ref Candidate best, ref double bestScore, ref int searched)
        {
            List<int> rest = order.GetRange(from, order.Count - from);
            for (int i = 0; i < ranked.Count; i++) { if (!order.Contains(i)) { rest.Add(i); } }

            const int Batch = 8;
            for (int start = 0; start < rest.Count && Losing(bestScore) && clock.ElapsedMilliseconds < TimeBudgetMs; start += Batch)
            {
                int size = Math.Min(Batch, rest.Count - start), first = start;
                double[] values = new double[size];
                System.Threading.Tasks.Parallel.For(0, size, k =>
                {
                    int i = rest[first + k];
                    Candidate candidate = ranked[i].candidate;
                    if (!candidate.IsFight) { values[k] = AfterReplyAndAnswer(candidate.End, opponent, false); return; }
                    (List<int> slots, double[] odds) mix = i < mixes.Length ? mixes[i] : (null, null);
                    if (mix.slots == null)
                    {
                        BotGameState before = candidate.BeforeFight;
                        FightValue(before, before.Figures[candidate.Attacker], before.Figures[candidate.Defender], out mix);
                    }
                    values[k] = DeepFight(candidate, mix, opponent, false);
                });
                for (int k = 0; k < size; k++)
                {
                    if (double.IsNaN(values[k])) { continue; }
                    searched++;
                    Candidate candidate = ranked[rest[first + k]].candidate;
                    double value = values[k] - Penalties(candidate, couldMove);
                    if (value > bestScore) { best = candidate; bestScore = value; }
                }
            }
        }

        private static int MoverOf(List<BotAction> actions)
        {
            foreach (BotAction action in actions) { if (action.Type == BotAction.Kind.Move) { return action.Figure.Index; } }
            return -1;
        }

        // Reorders a best-first list so the first `slots` hold its top half as they are, then the
        // best turn of each figure not in there yet, then the next best. Otherwise one good move
        // with every External Move variation fills them all and the other figures never get a look.
        private static void Vary<T>(List<T> sorted, int slots, Func<T, int> moverOf)
        {
            if (sorted.Count <= slots) { return; }
            int keep = (slots + 1) / 2;
            HashSet<int> seen = new HashSet<int>();
            for (int i = 0; i < keep; i++) { seen.Add(moverOf(sorted[i])); }
            int next = keep;
            for (int i = keep; i < sorted.Count && next < slots; i++)
            {
                if (!seen.Add(moverOf(sorted[i]))) { continue; }
                T item = sorted[i];
                sorted.RemoveAt(i);
                sorted.Insert(next++, item);
            }
        }

        private static BotTurnPlan Plan(Candidate best, double score, int tried, int searched, long milliseconds)
        {
            return new BotTurnPlan
            {
                Actions = best.Actions,
                Score = score,
                TurnsTried = tried,
                Searched = searched,
                Milliseconds = milliseconds,
                FinalPosition = best.FinalPosition,
            };
        }

        // Three steps: the opponent tries their most promising replies, the bot answers each
        // with its best turn as that turn ends, and the opponent picks the reply that leaves
        // the bot worst off
        private double AfterReplyAndAnswer(BotGameState state, BotPlanner opponent, bool mustFinish)
        {
            if (state.IsOver || state.Turn == me) { return evaluator.Evaluate(state, me); }

            List<Candidate> replies = opponent.Collect(state, true, true, out _);
            if (replies.Count == 0) { return evaluator.Evaluate(state, me); }
            replies.Sort((x, y) => y.Static.CompareTo(x.Static));

            double worst = double.MaxValue;
            foreach (Candidate reply in RepliesToAnswer(state, replies))
            {
                if (!mustFinish && Late()) { return double.NaN; }
                double value = reply.IsFight
                    ? FightValue(reply.BeforeFight, reply.BeforeFight.Figures[reply.Attacker], reply.BeforeFight.Figures[reply.Defender], BestAnswer, out _)
                    : BestAnswer(reply.End);
                if (!double.IsNaN(value)) { worst = Math.Min(worst, value); }
                if (Losing(worst)) { break; }       // no need to look for anything worse
            }
            return worst == double.MaxValue ? evaluator.Evaluate(state, me) : worst;
        }

        private bool Losing(double value) { return value <= -evaluator.W.WinNextMove * 0.5; }

        // The opponent's best-looking replies, plus the ones that go for the bot's goal: attacking
        // the unit on it or one shielding it, or stepping within reach of it. Those can win the
        // game a turn later while looking ordinary as the turn ends, so they always get checked.
        private List<Candidate> RepliesToAnswer(BotGameState state, List<Candidate> bestFirst)
        {
            int top = Math.Min(ReplyBeam, bestFirst.Count);
            List<Candidate> chosen = bestFirst.GetRange(0, top);
            if (GoalReplies <= 0) { return chosen; }

            int goal = BotEvaluator.OwnGoal(state.Board, me);
            HashSet<int> seen = new HashSet<int>();
            foreach (Candidate reply in chosen) { seen.Add(ReplyKind(reply)); }

            // Fights with the unit on the goal come first, then the rest, each best-looking first
            int added = 0;
            for (int pass = 0; pass < 2; pass++)
            {
                for (int r = top; r < bestFirst.Count && added < GoalReplies; r++)
                {
                    Candidate reply = bestFirst[r];
                    bool atGoal = reply.IsFight && reply.BeforeFight.Figures[reply.Defender].Tile == goal;
                    if (atGoal != (pass == 0) || seen.Contains(ReplyKind(reply)) || !OpensGoal(reply, goal)) { continue; }
                    seen.Add(ReplyKind(reply));
                    chosen.Add(reply);
                    added++;
                }
            }
            return chosen;
        }

        // Replies with the same fight, or the same figure moving without one, count as one kind
        private static int ReplyKind(Candidate reply)
        {
            return reply.IsFight ? 1000 + reply.Attacker * 100 + reply.Defender : reply.Mover;
        }

        // Whether the opponent could step onto the bot's goal next turn, if a fight in this reply knocks its target out
        private bool OpensGoal(Candidate reply, int goal)
        {
            BotGameState after = reply.IsFight ? reply.BeforeFight.Clone() : reply.End;
            if (after == null) { return false; }
            if (reply.IsFight)
            {
                after.Figures[reply.Defender].Removed = true;
                after.Figures[reply.Defender].Tile = -1;
            }
            foreach (BotFigure figure in after.Figures)
            {
                if (figure.Removed || figure.Owner == me || figure.Spawnable || after.Board.ParentHasBench[figure.Tile]) { continue; }
                if (evaluator.DistanceToGoal(figure) <= figure.Mp && after.PossiblePositions(figure).Contains(goal)) { return true; }
            }
            return false;
        }

        // The bot's best turn from here, judged as it ends
        private double BestAnswer(BotGameState state)
        {
            if (state.IsOver || state.Turn != me) { return evaluator.Evaluate(state, me); }
            return Math.Min(BestStaticValue(state), evaluator.W.WinLater);
        }

        // A fight the bot starts, three steps deep: it keeps the mix of moves it chose looking
        // two steps ahead, and each outcome is judged after the opponent's reply and its answer
        private double DeepFight(Candidate candidate, (List<int> slots, double[] odds) mix, BotPlanner opponent, bool mustFinish)
        {
            if (mix.slots == null) { return double.NaN; }
            BotGameState before = candidate.BeforeFight;
            BotFigure attacker = before.Figures[candidate.Attacker], defender = before.Figures[candidate.Defender];
            List<int> theirSlots = before.UsableFightMoves(defender);

            double total = 0, weight = 0;
            for (int i = 0; i < mix.slots.Count; i++)
            {
                if (mix.odds[i] < 0.01) { continue; }
                double worst = double.MaxValue;
                foreach (int theirSlot in theirSlots)
                {
                    BotGameState after = before.Clone();
                    if (!after.Fight(after.Figures[attacker.Index], after.Figures[defender.Index], mix.slots[i], theirSlot, evaluator.PushAway)) { continue; }
                    double value = AfterReplyAndAnswer(after, opponent, mustFinish);
                    if (double.IsNaN(value)) { return double.NaN; }
                    worst = Math.Min(worst, value);
                }
                if (worst == double.MaxValue) { continue; }
                total += mix.odds[i] * worst;
                weight += mix.odds[i];
            }
            return weight > 0 ? total / weight : double.NaN;
        }

        // Everything about the two figures that decides how a fight between them goes
        private static long FightKey(BotGameState state, BotFigure attacker, BotFigure defender)
        {
            long hash = 1469598103934665603L;
            void Mix(long value) { hash = (hash ^ value) * 1099511628211L; }
            Mix(state.Turn);
            foreach (BotFigure figure in new[] { attacker, defender })
            {
                Mix(figure.Index); Mix(figure.Tile); Mix(figure.Hp); Mix(figure.Atk); Mix(figure.Def); Mix(figure.FreshEffects);
                for (int i = 0; i < figure.Cooldowns.Length; i++) { Mix(figure.Cooldowns[i]); }
                for (int i = 0; i < figure.Buffs.Count; i++) { Mix(figure.Buffs.KeyAt(i) * 1000 + figure.Buffs.ValueAt(i)); }
                Mix(-1);
                for (int i = 0; i < figure.Debuffs.Count; i++) { Mix(figure.Debuffs.KeyAt(i) * 1000 + figure.Debuffs.ValueAt(i)); }
                Mix(figure.Incoming.IsEmpty ? -2 : -3);
            }
            return hash;
        }

        // The position's value to the bot once the opponent has made their best reply
        private double AfterReply(BotGameState state, BotPlanner opponent)
        {
            if (state.IsOver || state.Turn == me) { return evaluator.Evaluate(state, me); }
            return -opponent.BestStaticValue(state);
        }

        // The best score this player can reach in one turn, judging each turn as it ends
        public double BestStaticValue(BotGameState state)
        {
            Collect(state, false, out double best);
            return best == double.MinValue ? evaluator.Evaluate(state, me) : best;
        }

        // How many times each position recently ended one of the bot's turns (set by BotController)
        public Dictionary<string, int> RecentPositions;

        // Which tiles the player's own units stand on, whatever their health and wherever the enemy
        // is: a unit stepping back and forth while it gets worn down is still a repeat
        public static string FormationKey(BotGameState state, int player)
        {
            System.Text.StringBuilder key = new System.Text.StringBuilder(48);
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner != player || figure.Spawnable) { continue; }
                key.Append(figure.Index).Append(':').Append(state.Board.ParentHasBench[figure.Tile] ? -1 : figure.Tile).Append(';');
            }
            return key.ToString();
        }

        // Where every figure stands, its health and how many statuses it has, and whose turn it is
        public static string PositionKey(BotGameState state)
        {
            System.Text.StringBuilder key = new System.Text.StringBuilder(state.Figures.Count * 8);
            key.Append(state.Turn).Append('|');
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed) { continue; }
                key.Append(figure.Index).Append(':').Append(figure.Tile).Append(':').Append(figure.Hp)
                   .Append(':').Append(figure.Buffs.Count).Append(':').Append(figure.Debuffs.Count).Append(';');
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
            return FightValue(state, attacker, defender, after => evaluator.Evaluate(after, me), out myMix);
        }

        // A fight in a live battle: the same guessing game, with each outcome judged after the
        // opponent's best reply when the bot looks two turns ahead. Unlike in planning, big hits
        // cost extra, and so does wasting a block on a small one (WeighBigHits)
        public double BattleValue(BotGameState state, BotFigure attacker, BotFigure defender, out (List<int> slots, double[] odds) myMix)
        {
            if (Depth < 2) { return FightValue(state, attacker, defender, after => evaluator.Evaluate(after, me), out myMix, true); }
            BotPlanner opponent = new BotPlanner(BotGameState.Other(me), evaluator, random.Next());
            return FightValue(state, attacker, defender, after => AfterReply(after, opponent), out myMix, true);
        }

        private double FightValue(BotGameState state, BotFigure attacker, BotFigure defender, Func<BotGameState, double> judge, out (List<int> slots, double[] odds) myMix, bool live = false)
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
            double[,] healthLost = new double[mySlots.Count, theirSlots.Count];
            BotFigure mine = iAttack ? attacker : defender;
            bool legal = true;
            void Cell(int cell)
            {
                int i = cell / theirSlots.Count, j = cell % theirSlots.Count;
                BotGameState after = state.Clone();
                int attackerSlot = iAttack ? mySlots[i] : theirSlots[j];
                int defenderSlot = iAttack ? theirSlots[j] : mySlots[i];
                if (!after.Fight(after.Figures[attacker.Index], after.Figures[defender.Index], attackerSlot, defenderSlot, evaluator.PushAway))
                {
                    legal = false;
                    return;
                }
                payoff[i, j] = judge(after);
                if (live) { healthLost[i, j] = HealthShareLost(state, mine, after.Figures[mine.Index]); }
            }
            int cells = mySlots.Count * theirSlots.Count;
            if (live) { System.Threading.Tasks.Parallel.For(0, cells, Cell); }
            else { for (int cell = 0; cell < cells && legal; cell++) { Cell(cell); } }
            if (!legal) { return double.NaN; }
            if (live) { WeighBigHits(payoff, healthLost); }

            double[] odds = SolveZeroSum(payoff, out double value);
            myMix = (mySlots, odds);
            return value;
        }

        // The share of its full health a figure lost in a fight; all it had left if it was knocked out
        private static double HealthShareLost(BotGameState state, BotFigure before, BotFigure after)
        {
            bool knockedOut = after.Removed || after.Tile < 0 || state.Board.NameHasInfirmary[after.Tile];
            int lost = knockedOut ? before.Hp : Math.Max(0, before.Hp - after.Hp);
            return (double)lost / Math.Max(1, before.MaxHp);
        }

        // What the board score misses about a big hit. Taking one costs extra, growing with the
        // square of the share lost. And blocking a lesser move costs extra while the big hit is
        // still to come, since the block will be on cooldown when it lands. Both sides then mix as
        // usual, so the bot blocks big hits more often but never so predictably that baiting pays.
        private void WeighBigHits(double[,] payoff, double[,] healthLost)
        {
            int rows = payoff.GetLength(0), columns = payoff.GetLength(1);
            double[] most = new double[columns];   // the most each of their moves can take
            int big = 0;
            for (int c = 0; c < columns; c++)
            {
                for (int r = 0; r < rows; r++) { most[c] = Math.Max(most[c], healthLost[r, c]); }
                if (most[c] > most[big]) { big = c; }
            }

            for (int r = 0; r < rows; r++)
            {
                bool blocks = most[big] > 0 && healthLost[r, big] <= 0;
                for (int c = 0; c < columns; c++)
                {
                    payoff[r, c] -= evaluator.W.BigHit * healthLost[r, c] * healthLost[r, c];
                    if (blocks && most[c] * 1.5 <= most[big]) { payoff[r, c] -= evaluator.W.BaitedBlock * most[big]; }
                }
            }
        }

        // The row player's best mix in a zero-sum game, and what it guarantees, by fictitious play
        // (each side keeps answering the other's history of picks). Plenty for a 3 by 3 game.
        public static double[] SolveZeroSum(double[,] payoff, out double value)
        {
            int rows = payoff.GetLength(0), columns = payoff.GetLength(1);

            // A move that's best whatever the other side does, and the same for them: no need to mix
            double maximin = double.MinValue, minimax = double.MaxValue;
            int safest = 0;
            for (int r = 0; r < rows; r++)
            {
                double worst = double.MaxValue;
                for (int c = 0; c < columns; c++) { worst = Math.Min(worst, payoff[r, c]); }
                if (worst > maximin) { maximin = worst; safest = r; }
            }
            for (int c = 0; c < columns; c++)
            {
                double most = double.MinValue;
                for (int r = 0; r < rows; r++) { most = Math.Max(most, payoff[r, c]); }
                minimax = Math.Min(minimax, most);
            }
            if (maximin >= minimax - 1e-9)
            {
                double[] pure = new double[rows];
                pure[safest] = 1;
                value = maximin;
                return pure;
            }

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
