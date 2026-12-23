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
        public int Searched;            // how many of them were looked at as far ahead as StepsAhead
        public int StepsAhead;
        public long Milliseconds;
        public int Remembered;          // positions it already had the answer to
        public string FinalPosition;    // PositionKey after the turn, when it ends without a fight

        public override string ToString()
        {
            return string.Join(", ", Actions.ConvertAll(a => a.ToString())) + $" (score {Score:0.0}, {TurnsTried} turns tried, {Searched} looked at {StepsAhead} steps ahead, {Remembered} remembered, {Milliseconds} ms)";
        }
    }

    // Tries every legal whole turn in the model, looks several turns ahead at the best-looking
    // ones and plays the one that turns out best. A fight is valued as a guessing game: the opponent picks a move at the same
    // time, so the bot mixes its moves the way that does best against their best reply.
    public sealed class BotPlanner
    {
        private readonly int me;
        private readonly BotEvaluator evaluator;
        private readonly Random random;

        public BotPlanner(int player, BotEvaluator evaluator, int seed, BotMemory memory = null)
        {
            me = player;
            this.evaluator = evaluator;
            this.memory = memory;
            random = new Random(seed);
        }

        private readonly BotMemory memory;  // null: works everything out again every time

        #region Whole turns
        // The bot looks one step further at a time (its turn, the reply, its answer, the reply to
        // that...), each time at fewer of its turns, always the best-looking ones from the step before.
        public int Depth = 6;               // the most steps to look ahead
        public int[] RootBeam = { 0, 0, 1000, 48, 20, 12, 8 };      // [steps] how many of its own turns get looked at that far
        public int[] TurnBeam = { 0, 0, 6, 5, 4, 3 };              // [steps left] how many turns either side considers in between...
        public int[] GoalBeam = { 0, 0, 4, 3, 2, 2 };              // ...plus up to this many that threaten the other side's goal, however they look
        public int TimeBudgetMs = 3000;     // stop searching after this, keeping the best so far
        public bool VariedBeam = true;      // look deeper at turns that move different figures, not only the top scores
        public bool RepeatByFormation = true;   // what counts as repeating: the bot's units on the same tiles (false: the whole position, health included)

        // One step of a turn packed into a number, so trying turns creates nothing to clean up
        private static int Pack(BotAction.Kind kind, int figure, int slot, int target, int tile)
        {
            return (int)kind | figure << 2 | (slot + 1) << 8 | (target + 1) << 10 | (tile + 1) << 17;
        }
        private static BotAction.Kind KindOf(int step) { return (BotAction.Kind)(step & 3); }
        private static int FigureOf(int step) { return (step >> 2) & 63; }
        private static int SlotOf(int step) { return ((step >> 8) & 3) - 1; }
        private static int TargetOf(int step) { return ((step >> 10) & 127) - 1; }
        private static int TileOf(int step) { return (step >> 17) - 1; }

        // Up to four steps in order; Mover is which figure moves, if any
        private struct Path
        {
            private int first, second, third, fourth;
            public int Count;
            public int Mover;       // figure index + 1, 0 for none

            public Path With(int step)
            {
                Path longer = this;
                switch (Count)
                {
                    case 0: longer.first = step; break;
                    case 1: longer.second = step; break;
                    case 2: longer.third = step; break;
                    default: longer.fourth = step; break;
                }
                longer.Count++;
                if (KindOf(step) == BotAction.Kind.Move) { longer.Mover = FigureOf(step) + 1; }
                return longer;
            }

            public int this[int i] { get { return i == 0 ? first : i == 1 ? second : i == 2 ? third : fourth; } }
        }

        // One whole turn a player could play, and where it leads
        private sealed class Candidate
        {
            public Path Steps;
            public double Static;               // the position's score as the turn ends (a fight: its mixed value)
            public BotGameState End;            // the position after the turn, when it has no fight
            public BotGameState BeforeFight;    // the position the fight starts from
            public int Attacker, Defender;      // -1 without a fight
            public bool IsFight { get { return Attacker >= 0; } }
            public int Mover { get { return Steps.Mover - 1; } }

            // Only for the bot's own turns, not the ones considered further on
            public string FinalPosition;
            public double Penalty;
            public double Danger;               // the chance the opponent can then force their way onto the bot's goal...
            public double Promise;              // ...and the bot onto theirs
            public double Value;                // the latest search's answer, penalty included
        }

        // The turns found from one position. The lists get used again, and so do the positions in
        // them, so Free it once nothing needs them.
        private sealed class Turns
        {
            public Candidate[] Items = new Candidate[256];
            public int Count;
            public bool Keep;                   // false: only the best score matters
            public double Best;
            public readonly Dictionary<long, double> FightGains = new Dictionary<long, double>();
            public readonly List<BotGameState> States = new List<BotGameState>();

            [ThreadStatic] private static Stack<Turns> used;

            public static Turns New(bool keep)
            {
                Turns turns = used != null && used.Count > 0 ? used.Pop() : new Turns();
                turns.Keep = keep;
                turns.Count = 0;
                turns.Best = double.MinValue;
                turns.FightGains.Clear();
                return turns;
            }

            public void Free()
            {
                foreach (BotGameState state in States) { state.Release(); }
                States.Clear();
                for (int i = 0; i < Count; i++) { Items[i].End = Items[i].BeforeFight = null; }     // or they'd stay in memory
                if (used == null) { used = new Stack<Turns>(); }
                used.Push(this);
            }

            public void Add(in Path steps, double value, BotGameState end, BotGameState beforeFight, int attacker, int defender)
            {
                if (value > Best) { Best = value; }
                if (!Keep) { return; }
                if (Count == Items.Length) { Array.Resize(ref Items, Count * 2); }
                Candidate candidate = Items[Count] ?? (Items[Count] = new Candidate());
                Count++;
                candidate.Steps = steps;
                candidate.Static = value;
                candidate.End = end;
                candidate.BeforeFight = beforeFight;
                candidate.Attacker = attacker;
                candidate.Defender = defender;
            }

            // A copy of a position: kept with the turns that lead there, or given back by Done
            public BotGameState Copy(BotGameState state)
            {
                BotGameState copy = state.Clone();
                if (Keep) { States.Add(copy); }
                return copy;
            }
            public void Done(BotGameState copy) { if (!Keep) { copy.Release(); } }

            private static readonly Comparer<Candidate> BestFirst = Comparer<Candidate>.Create((x, y) => y.Static.CompareTo(x.Static));
            public void Sort() { Array.Sort(Items, 0, Count, BestFirst); }
        }

        // Every legal whole turn from here for the player to move: an optional External Move
        // before or after an optional move, then a fight or the end of the turn.
        // estimateFights: most fights repeat with only some other figure moved. A fight between the
        // same two figures, in the same places and condition, is taken to be worth the same amount
        // more (or less) than ending the turn as it was the first time; only a fight not seen yet
        // gets played out. Good enough for everything but the bot's own turns.
        private void Explore(BotGameState start, int side, bool estimateFights, Turns turns)
        {
            Path path = new Path();
            bool externalFree = !start.ExternalUsed;
            Moves(start, side, path, externalFree, estimateFights, turns);
            if (!externalFree) { return; }

            Span<int> externals = stackalloc int[128];
            int count = Externals(start, side, externals);
            for (int i = 0; i < count; i++)
            {
                BotGameState after = turns.Copy(start);
                if (Apply(after, externals[i]))
                {
                    Path longer = path.With(externals[i]);
                    if (after.IsOver) { turns.Add(longer, evaluator.Evaluate(after, side), after, null, -1, -1); }
                    else { Moves(after, side, longer, false, estimateFights, turns); }
                }
                turns.Done(after);
            }
        }

        private void Moves(BotGameState state, int side, in Path path, bool externalFree, bool estimateFights, Turns turns)
        {
            AfterMove(state, side, path, externalFree, estimateFights, turns);      // no move
            if (state.MovementTurns < 1) { return; }

            Span<int> tiles = stackalloc int[64];
            for (int f = 0; f < state.Figures.Count; f++)
            {
                BotFigure figure = state.Figures[f];
                if (figure.Removed || figure.Owner != side || state.Board.NameHasInfirmary[figure.Tile] || BotGameState.IsWaiting(figure)) { continue; }
                int count = state.ReachableTiles(figure, tiles);
                for (int i = 0; i < count; i++)
                {
                    BotGameState after = turns.Copy(state);
                    if (after.Move(after.Figures[f], tiles[i]))
                    {
                        AfterMove(after, side, path.With(Pack(BotAction.Kind.Move, f, -1, -1, tiles[i])), externalFree, estimateFights, turns);
                    }
                    turns.Done(after);
                }
            }
        }

        private void AfterMove(BotGameState state, int side, in Path path, bool externalFree, bool estimateFights, Turns turns)
        {
            if (state.IsOver)
            {
                turns.Add(path, evaluator.Evaluate(state, side), state, null, -1, -1);
                return;
            }
            Finish(state, side, path, estimateFights, turns);
            if (!externalFree) { return; }

            Span<int> externals = stackalloc int[128];
            int count = Externals(state, side, externals);
            for (int i = 0; i < count; i++)
            {
                BotGameState after = turns.Copy(state);
                if (Apply(after, externals[i]))
                {
                    Path longer = path.With(externals[i]);
                    if (after.IsOver) { turns.Add(longer, evaluator.Evaluate(after, side), after, null, -1, -1); }
                    else { Finish(after, side, longer, estimateFights, turns); }
                }
                turns.Done(after);
            }
        }

        private void Finish(BotGameState state, int side, in Path path, bool estimateFights, Turns turns)
        {
            BotGameState ended = turns.Copy(state);
            ended.EndTurn();
            double endValue = evaluator.Evaluate(ended, side);
            turns.Add(path.With((int)BotAction.Kind.EndTurn), endValue, ended, null, -1, -1);
            turns.Done(ended);

            if (!state.CanAttack) { return; }
            for (int a = 0; a < state.Figures.Count; a++)
            {
                BotFigure attacker = state.Figures[a];
                if (attacker.Removed || attacker.Owner != side || !attacker.AbleToFight || state.Board.ParentHasBench[attacker.Tile]) { continue; }
                foreach (int tile in state.Board.Adjacent[attacker.Tile])
                {
                    BotFigure defender = state.EnemyAt(tile, side);
                    if (defender == null || !state.CanAttackWith(attacker, defender)) { continue; }
                    double value;
                    long key = estimateFights ? FightKey(state, attacker, defender) : 0;
                    if (estimateFights && turns.FightGains.TryGetValue(key, out double gain)) { value = endValue + gain; }
                    else
                    {
                        value = StaticFight(state, attacker, defender, side);
                        if (estimateFights) { turns.FightGains[key] = value - endValue; }
                    }
                    if (double.IsNaN(value)) { continue; }
                    turns.Add(path.With(Pack(BotAction.Kind.Attack, a, -1, defender.Index, -1)), value, null, state, a, defender.Index);
                }
            }
        }

        // Every External Move the game would accept
        private static int Externals(BotGameState state, int side, Span<int> options)
        {
            int count = 0;
            for (int f = 0; f < state.Figures.Count; f++)
            {
                BotFigure figure = state.Figures[f];
                if (figure.Removed || figure.Owner != side) { continue; }
                for (int slot = 0; slot < 3; slot++)
                {
                    if (!state.CanUseExternal(figure, slot)) { continue; }
                    switch (figure.Moves[slot].Id)
                    {
                        case MoveId.HeatSiphon:
                            options[count++] = Pack(BotAction.Kind.External, f, slot, -1, -1);
                            break;
                        case MoveId.Fortification:
                            foreach (int tile in state.Board.Adjacent[figure.Tile])
                            {
                                if (!state.Board.ParentHasBench[tile] && state.CanFortify(figure, tile)) { options[count++] = Pack(BotAction.Kind.External, f, slot, -1, tile); }
                            }
                            break;
                        default:
                            for (int t = 0; t < state.Figures.Count; t++)
                            {
                                if (state.CanTarget(figure, slot, state.Figures[t])) { options[count++] = Pack(BotAction.Kind.External, f, slot, t, -1); }
                            }
                            break;
                    }
                }
            }
            return count;
        }

        // Cleansing Rose removes a random debuff in the game: plan for the first
        private static bool Apply(BotGameState state, int external)
        {
            int target = TargetOf(external);
            return state.UseExternal(state.Figures[FigureOf(external)], SlotOf(external), target >= 0 ? state.Figures[target] : null, TileOf(external), 0);
        }

        // Passing is usually a losing habit, so a turn without a move costs something when a
        // move was possible (but isn't forbidden), and so does ending where it recently ended
        private double PenaltyOf(Candidate candidate, bool couldMove)
        {
            double penalty = 0;
            if (couldMove && candidate.Mover < 0) { penalty += evaluator.W.NoMove; }
            if (candidate.FinalPosition != null && RecentPositions != null && RecentPositions.TryGetValue(candidate.FinalPosition, out int times))
            {
                penalty += evaluator.W.Repeat * times;
            }
            return penalty;
        }

        private System.Diagnostics.Stopwatch searchClock;
        private bool Late() { return stop || (searchClock != null && searchClock.ElapsedMilliseconds > TimeBudgetMs); }

        // Gives up whatever it's working on
        private volatile bool stop;
        public bool Stop { get { return stop; } set { stop = value; } }

        // One core stays free for the game itself
        public int Workers = Math.Max(1, Environment.ProcessorCount - 1);
        private int remembered;

        // The bot's turn for this position, looking as far ahead as time allows
        public BotTurnPlan BestTurn(BotGameState start)
        {
            System.Diagnostics.Stopwatch clock = System.Diagnostics.Stopwatch.StartNew();
            searchClock = clock;
            remembered = 0;
            Turns turns = Turns.New(true);
            Explore(start, me, false, turns);
            List<Candidate> ranked = new List<Candidate>(turns.Count);
            bool couldMove = false;
            for (int i = 0; i < turns.Count; i++) { if (turns.Items[i].Mover >= 0) { couldMove = true; } }

            // A turn that wins right now is always the one to play, the shortest if there are several
            Candidate win = null;
            for (int i = 0; i < turns.Count; i++)
            {
                Candidate candidate = turns.Items[i];
                if (candidate.End != null && candidate.End.Winner == me && (win == null || candidate.Steps.Count < win.Steps.Count)) { win = candidate; }
                BotGameState end = candidate.End;
                candidate.FinalPosition = end != null && !end.IsOver ? (RepeatByFormation ? FormationKey(end, me) : PositionKey(end)) : null;
                candidate.Penalty = PenaltyOf(candidate, couldMove);
                candidate.Danger = candidate.Promise = 0;
                ranked.Add(candidate);
            }
            if (win != null)
            {
                win.Value = win.Static;
                return Plan(start, turns, win, 0, 1, clock);
            }

            // What the opponent could force after each turn comes first: turns that let them
            // through drop to the bottom, so the time goes to the ones that hold
            if (RaceSearch)
            {
                System.Threading.Tasks.Parallel.For(0, Math.Min(Workers, ranked.Count), worker =>
                {
                    for (int i = worker; i < ranked.Count && !Late(); i += Math.Min(Workers, ranked.Count))
                    {
                        BotGameState end = ranked[i].End;
                        if (end == null || end.IsOver) { continue; }
                        ranked[i].Danger = RaceChance(end, BotGameState.Other(me), RaceMoves);
                        if (ranked[i].Danger < 1 && CanReachGoal(end, me)) { ranked[i].Promise = DefendedChance(end, me, RaceMoves); }
                    }
                });
            }
            foreach (Candidate candidate in ranked)
            {
                candidate.Value = WithRace(candidate, candidate.Static) - candidate.Penalty + random.NextDouble() * 0.01;
            }

            ranked.Sort((x, y) => y.Value.CompareTo(x.Value));
            Candidate best = ranked[0];
            int searched = 0, reached = 1;
            for (int steps = 2; steps <= Depth && !Late(); steps++)
            {
                int width = Math.Min(RootBeam[steps], ranked.Count);
                if (VariedBeam) { Vary(ranked, width, c => c.Mover); }
                int done = LookAhead(ranked, 0, width, steps, clock);

                // While every turn so far loses, look at more of them until one doesn't. As far
                // ahead as it goes, any time left goes to more turns too.
                while (done == width && width < ranked.Count && ((steps == Depth && !thinkingAhead) || Losing(BestOf(ranked, done).Value)) && !Late())
                {
                    int more = Math.Min(Workers, ranked.Count - width);
                    done += LookAhead(ranked, width, more, steps, clock);
                    width += more;
                }

                // A step cut short only counts once it covers enough of the turns to trust its pick.
                // If all it covered lose, a turn it didn't get to is the better bet.
                bool enough = done > 0 && (done == width || done >= Math.Min(width, 4));
                if (enough) { best = BestOf(ranked, done); }
                if (Losing(best.Value))
                {
                    Candidate hope = null;
                    for (int i = done; i < ranked.Count; i++) { if (!Losing(ranked[i].Value) && (hope == null || ranked[i].Value > hope.Value)) { hope = ranked[i]; } }
                    if (hope != null) { best = hope; break; }
                }
                if (!enough) { break; }
                searched = done;
                reached = steps;
                ranked.Sort(0, done, Comparer<Candidate>.Create((x, y) => y.Value.CompareTo(x.Value)));
                if (done < width) { break; }
            }
            return Plan(start, turns, best, searched, reached, clock);
        }

        private static Candidate BestOf(List<Candidate> ranked, int count)
        {
            Candidate best = ranked[0];
            for (int i = 1; i < count; i++) { if (ranked[i].Value > best.Value) { best = ranked[i]; } }
            return best;
        }

        // Judges ranked[from..from+count) that many steps ahead, shared over the CPU cores, best-looking
        // first. Returns how many from the front got finished before time ran out: those have new Values.
        private int LookAhead(List<Candidate> ranked, int from, int count, int steps, System.Diagnostics.Stopwatch clock)
        {
            double[] values = new double[count];
            for (int i = 0; i < count; i++) { values[i] = double.NaN; }
            int next = -1;
            double bestSoFar = from > 0 ? BestOf(ranked, from).Value : double.MinValue;
            object gate = new object();
            System.Threading.Tasks.Parallel.For(0, Math.Min(Workers, count), worker =>
            {
                while (true)
                {
                    int i = System.Threading.Interlocked.Increment(ref next);
                    if (i >= count || Late()) { return; }
                    Candidate candidate = ranked[from + i];

                    // Once a turn is known to end up worse than another, how much worse doesn't matter
                    double floor;
                    lock (gate) { floor = bestSoFar == double.MinValue ? double.MinValue : bestSoFar + candidate.Penalty; }
                    double value = candidate.IsFight
                        ? FightAhead(candidate.BeforeFight, candidate.Attacker, candidate.Defender, me, steps - 1)
                        : AfterTurn(candidate.End, me, steps - 1, floor, double.MaxValue);
                    if (double.IsNaN(value)) { continue; }
                    value = WithRace(candidate, value) - candidate.Penalty;
                    values[i] = value;
                    lock (gate) { bestSoFar = Math.Max(bestSoFar, value); }
                }
            });

            int finished = 0;
            while (finished < count && !double.IsNaN(values[finished])) { finished++; }
            for (int i = 0; i < finished; i++) { ranked[from + i].Value = values[i]; }
            return finished;
        }

        // What a position is worth to side with that many more steps looked at, whoever moves next.
        // Values outside floor..ceiling may come back as anything on that side of it: they can't
        // change the choice. NaN when time ran out.
        private double AfterTurn(BotGameState state, int side, int steps, double floor, double ceiling)
        {
            if (state.IsOver) { return evaluator.Evaluate(state, side); }
            if (steps <= 0) { return evaluator.Evaluate(state, side); }
            if (state.Turn == side) { return BestFrom(state, side, steps, floor, ceiling); }
            return -BestFrom(state, state.Turn, steps, -ceiling, -floor);
        }

        // The best the player to move can get from here
        private double BestFrom(BotGameState state, int side, int steps, double floor, double ceiling)
        {
            if (Late()) { return double.NaN; }
            long key = 0;
            if (memory != null)
            {
                key = BotGameState.Mix(state.Key(), steps);
                if (memory.Find(key, floor, ceiling, out double known)) { remembered++; return known; }     // a rough count: threads can miss one
            }
            double value = WorkOut(state, side, steps, floor, ceiling, out bool all);
            if (memory != null && !double.IsNaN(value)) { memory.Store(key, value, all ? BotMemory.Exact : value >= ceiling ? BotMemory.AtLeast : value <= floor ? BotMemory.AtMost : BotMemory.Exact); }
            return value;
        }

        // all: the answer holds whatever floor and ceiling were
        private double WorkOut(BotGameState state, int side, int steps, double floor, double ceiling, out bool all)
        {
            all = true;
            if (RaceSearch && steps > 1 && RaceChance(state, side, RaceMoves) > 0.99) { return Later(evaluator.W.WinNextMove); }
            Turns turns = Turns.New(steps > 1);
            Explore(state, side, true, turns);
            if (turns.Best == double.MinValue)
            {
                turns.Free();
                return evaluator.Evaluate(state, side);
            }
            if (steps == 1)
            {
                double best = turns.Best;
                turns.Free();
                return Later(best);
            }

            all = false;
            turns.Sort();
            int count = PickTurns(turns, side, steps);
            double most = double.MinValue;
            bool late = false;
            for (int i = 0; i < count; i++)
            {
                Candidate turn = turns.Items[i];
                double value = turn.IsFight
                    ? LikelyFightAhead(turn.BeforeFight, turn.Attacker, turn.Defender, side, steps - 1)
                    : AfterTurn(turn.End, side, steps - 1, Math.Max(floor, most), ceiling);
                if (double.IsNaN(value))
                {
                    if (Late()) { late = true; break; }
                    continue;
                }
                most = Math.Max(most, value);
                if (most >= ceiling || most >= evaluator.W.WinNextMove * 0.5) { break; }     // good enough already
            }
            turns.Free();
            if (late) { return double.NaN; }
            return most == double.MinValue ? evaluator.Evaluate(state, side) : Later(most);
        }

        // A win or loss further off counts a little less, so the bot takes the quickest win and
        // holds out the longest
        private double Later(double value)
        {
            double sure = evaluator.W.WinNextMove * 0.5;
            if (value > sure) { return Math.Min(value, evaluator.W.WinLater) - 500; }
            if (value < -sure) { return Math.Max(value, -evaluator.W.WinLater) + 500; }
            return value;
        }

        private bool Losing(double value) { return value <= -evaluator.W.WinNextMove * 0.5; }

        // Brings the turns worth looking into to the front of a sorted list: the best-looking ones,
        // each a different idea, plus the ones that go for the other side's goal: attacking the
        // unit on it, stepping within reach of it, or attacking one shielding it. Those can win the
        // game a turn later while looking ordinary as the turn ends, so they always get checked.
        // Returns how many.
        private int PickTurns(Turns turns, int side, int steps)
        {
            int top = Math.Min(TurnBeam[steps], turns.Count), limit = GoalBeam[steps];
            int goal = BotEvaluator.TargetGoal(turns.Items[0].IsFight ? turns.Items[0].BeforeFight.Board : turns.Items[0].End.Board, side);
            Span<int> seen = stackalloc int[top + limit];
            int count = 0;
            for (int pass = 0; pass < 4; pass++)
            {
                int most = pass == 0 ? top : top + limit;
                for (int i = count; i < turns.Count && count < most; i++)
                {
                    Candidate turn = turns.Items[i];
                    if (pass == 1 && !(turn.IsFight && turn.BeforeFight.Figures[turn.Defender].Tile == goal)) { continue; }
                    if (pass == 2 && turn.IsFight) { continue; }
                    int kind = TurnKind(turn);
                    if (seen.Slice(0, count).IndexOf(kind) >= 0 || (pass > 0 && !OpensGoal(turn, side, goal))) { continue; }
                    seen[count] = kind;
                    for (int j = i; j > count; j--) { turns.Items[j] = turns.Items[j - 1]; }
                    turns.Items[count++] = turn;
                }
            }
            return count;
        }

        // Turns with the same fight, or the same figure moving to the same tile without one, count
        // as one idea. Where it moves matters: next to the goal is nothing like onto a spawn point.
        private static int TurnKind(Candidate turn)
        {
            if (turn.IsFight) { return 100000 + turn.Attacker * 100 + turn.Defender; }
            for (int i = 0; i < turn.Steps.Count; i++)
            {
                if (KindOf(turn.Steps[i]) == BotAction.Kind.Move) { return turn.Mover * 100 + TileOf(turn.Steps[i]); }
            }
            return -1;
        }

        // Whether side could step onto the goal with its next turn, if a fight in this one knocks its target out
        private bool OpensGoal(Candidate turn, int side, int goal)
        {
            BotGameState after = turn.IsFight ? turn.BeforeFight : turn.End;
            BotFigure target = turn.IsFight ? after.Figures[turn.Defender] : null;
            BotBoard board = after.Board;
            ulong occupied = after.OccupiedTiles();
            if (target != null) { occupied &= ~BotBoard.Bit(target.Tile); }
            if ((occupied & BotBoard.Bit(goal)) != 0) { return false; }

            ulong seen = BotBoard.Bit(goal), edge = seen;
            for (int step = 1; step <= 4 && edge != 0; step++)
            {
                ulong ring = board.StepsInto(edge) & ~seen;
                seen |= ring;
                for (int i = 0; i < after.Figures.Count; i++)
                {
                    BotFigure figure = after.Figures[i];
                    if (figure.Removed || figure == target || figure.Owner != side || figure.Spawnable || figure.Mp < step) { continue; }
                    if ((ring & BotBoard.Bit(figure.Tile)) != 0 && !board.ParentHasBench[figure.Tile]) { return true; }
                }
                edge = ring & ~occupied;
            }
            return false;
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

        private BotTurnPlan Plan(BotGameState start, Turns turns, Candidate best, int searched, int steps, System.Diagnostics.Stopwatch clock)
        {
            BotTurnPlan plan = new BotTurnPlan
            {
                Score = best.Value,
                TurnsTried = turns.Count,
                Searched = searched,
                StepsAhead = steps,
                Remembered = remembered,
                FinalPosition = best.FinalPosition,
            };
            for (int i = 0; i < best.Steps.Count; i++)
            {
                int step = best.Steps[i];
                BotAction action = new BotAction { Type = KindOf(step) };
                if (action.Type != BotAction.Kind.EndTurn)
                {
                    action.Figure = start.Figures[FigureOf(step)];
                    action.Slot = SlotOf(step);
                    action.Tile = TileOf(step);
                    if (TargetOf(step) >= 0) { action.Target = start.Figures[TargetOf(step)]; }
                }
                plan.Actions.Add(action);
            }
            turns.Free();
            plan.Milliseconds = clock.ElapsedMilliseconds;
            return plan;
        }

        // Everything about the two figures that decides how a fight between them goes
        private static long FightKey(BotGameState state, BotFigure attacker, BotFigure defender)
        {
            return Mix(Mix(Mix(1469598103934665603L, state.Turn), attacker), defender);
        }

        private static long Mix(long hash, long value) { return unchecked((hash ^ value) * 1099511628211L); }

        private static long Mix(long hash, BotFigure figure)
        {
            hash = Mix(Mix(Mix(Mix(Mix(Mix(hash, figure.Index), figure.Tile), figure.Hp), figure.Atk), figure.Def), figure.FreshEffects);
            for (int i = 0; i < figure.Cooldowns.Length; i++) { hash = Mix(hash, figure.Cooldowns[i]); }
            for (int i = 0; i < figure.Buffs.Count; i++) { hash = Mix(hash, figure.Buffs.KeyAt(i) * 1000 + figure.Buffs.ValueAt(i)); }
            hash = Mix(hash, -1);
            for (int i = 0; i < figure.Debuffs.Count; i++) { hash = Mix(hash, figure.Debuffs.KeyAt(i) * 1000 + figure.Debuffs.ValueAt(i)); }
            return Mix(hash, figure.Incoming.IsEmpty ? -2 : -3);
        }

        // The best score this player can reach in one turn, judging each turn as it ends
        public double BestStaticValue(BotGameState state)
        {
            Turns turns = Turns.New(false);
            Explore(state, me, true, turns);
            double best = turns.Best;
            turns.Free();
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
        #endregion

        #region Thinking on the opponent's turn
        private bool thinkingAhead;
        private readonly Dictionary<long, (int place, int steps)> guesses = new Dictionary<long, (int place, int steps)>();
        public int Guesses { get { return guesses.Count; } }

        // Where this position came among the ones it expected (1: the likeliest, 0: not at all) and
        // how many steps ahead it had looked from there. Only once it has stopped thinking ahead.
        public (int place, int steps) Guess(BotGameState state) { return guesses.TryGetValue(state.Key(), out (int place, int steps) guess) ? guess : (0, 0); }

        // Works out its answers to the turns the opponent is likeliest to play from here, the
        // dangerous ones first, until Stop. The answers end up in the memory, so when its own turn
        // comes the search flies through what it has already seen and spends its time further on.
        public void ThinkAhead(BotGameState start)
        {
            guesses.Clear();
            if (start.IsOver || start.Turn == me) { return; }
            int them = start.Turn;
            List<(BotGameState state, double rank)> likely = new List<(BotGameState, double)>();

            Turns turns = Turns.New(true);
            Explore(start, them, true, turns);
            turns.Sort();
            HashSet<int> seen = new HashSet<int>();
            for (int i = 0; i < turns.Count && !stop; i++)
            {
                // One of each idea, with and without an External Move
                Candidate turn = turns.Items[i];
                bool external = false;
                for (int s = 0; s < turn.Steps.Count; s++) { external |= KindOf(turn.Steps[s]) == BotAction.Kind.External; }
                if (!seen.Add(TurnKind(turn) * 2 + (external ? 1 : 0))) { continue; }
                if (turn.IsFight) { AddFight(likely, turn.BeforeFight, turn.Attacker, turn.Defender, turn.Static); continue; }
                if (turn.End.IsOver) { continue; }
                double danger = CanReachGoal(turn.End, them) ? DefendedChance(turn.End, them, RaceMoves) : 0;
                AddGuess(likely, turn.End, turn.Static + 500 * danger);
            }
            turns.Free();
            likely.Sort((x, y) => y.rank.CompareTo(x.rank));
            Prepare(likely);
        }

        // The same once the fight is on: only its outcomes are left
        public void ThinkAheadOfFight(BotGameState start, int attacker, int defender)
        {
            guesses.Clear();
            List<(BotGameState state, double rank)> likely = new List<(BotGameState, double)>();
            AddFight(likely, start, attacker, defender, 0);
            likely.Sort((x, y) => y.rank.CompareTo(x.rank));
            Prepare(likely);
        }

        private void AddGuess(List<(BotGameState state, double rank)> likely, BotGameState position, double rank)
        {
            BotGameState copy = position.Clone();
            copy.KnockedOut[1] = copy.KnockedOut[2] = 0;       // counted from the start of the bot's own turn
            if (!copy.IsOver && copy.Turn == me && guesses.TryAdd(copy.Key(), (0, 0))) { likely.Add((copy, rank)); }
        }

        private void AddFight(List<(BotGameState state, double rank)> likely, BotGameState before, int attacker, int defender, double rank)
        {
            Span<int> attackerSlots = stackalloc int[3], defenderSlots = stackalloc int[3];
            int attackerCount = before.UsableFightMoves(before.Figures[attacker], attackerSlots);
            int defenderCount = before.UsableFightMoves(before.Figures[defender], defenderSlots);
            for (int a = 0; a < attackerCount; a++)
            {
                for (int d = 0; d < defenderCount; d++)
                {
                    BotGameState after = before.Clone();
                    // A little lower for each outcome: any one of them is less likely than a turn without a fight
                    if (after.Fight(after.Figures[attacker], after.Figures[defender], attackerSlots[a], defenderSlots[d], evaluator.Push)) { AddGuess(likely, after, rank - 20 * (a + d)); }
                    after.Release();
                }
            }
        }

        // The likeliest few as deep as possible beats all of them a little: rounds of how many
        // to look at, and how far, taking what earlier rounds worked out from the memory
        private static readonly (int count, int steps)[] AheadRounds =
            { (3, 4), (10, 4), (3, 5), (30, 4), (10, 5), (3, 6), (1000, 4), (30, 5), (10, 6), (1000, 5), (1000, 6) };

        private void Prepare(List<(BotGameState state, double rank)> likely)
        {
            for (int i = 0; i < likely.Count; i++) { guesses[likely[i].state.Key()] = (i + 1, 0); }
            int fullDepth = Depth, fullTime = TimeBudgetMs;
            thinkingAhead = true;
            TimeBudgetMs = int.MaxValue;
            try
            {
                foreach ((int count, int steps) in AheadRounds)
                {
                    Depth = Math.Min(steps, fullDepth);
                    for (int i = 0; i < Math.Min(count, likely.Count) && !stop; i++)
                    {
                        long key = likely[i].state.Key();
                        if (guesses[key].steps >= Depth) { continue; }
                        BestTurn(likely[i].state);
                        if (!stop) { guesses[key] = (i + 1, Depth); }
                    }
                }
            }
            finally
            {
                Depth = fullDepth;
                TimeBudgetMs = fullTime;
                thinkingAhead = false;
            }
        }
        #endregion

        #region Races to the goal
        // A run at the goal: a side keeps stepping within reach of it, and the other must stop it
        // every time. So few turns matter that this sees much further than the full search. The
        // runner only steps, never fights, so it can do at least this well.
        public bool RaceSearch = true;
        public int RaceMoves = 2;           // how many times the runner may step within reach before the winning step

        private double WithRace(Candidate candidate, double value)
        {
            double sure = evaluator.W.WinNextMove - 2000;
            if (candidate.Danger > 0 && !Losing(value)) { value = Math.Min(value, value * (1 - candidate.Danger) - sure * candidate.Danger); }
            if (candidate.Promise > 0 && !Losing(-value)) { value = Math.Max(value, value * (1 - candidate.Promise) + sure * candidate.Promise); }
            return value;
        }

        // Whether one of side's figures could walk onto the goal in one move as the board stands
        private static bool CanReachGoal(BotGameState state, int side)
        {
            ulong goal = BotBoard.Bit(BotEvaluator.TargetGoal(state.Board, side));
            for (int i = 0; i < state.Figures.Count; i++) { if (Reaches(state, state.Figures[i], side, goal)) { return true; } }
            return false;
        }

        private static bool Reaches(BotGameState state, BotFigure figure, int side, ulong goal)
        {
            return Runs(state, figure, side) && (state.ReachableTiles(figure) & goal) != 0;
        }

        private static bool Runs(BotGameState state, BotFigure figure, int side)
        {
            return !figure.Removed && figure.Owner == side && !figure.Spawnable && figure.Tile >= 0
                && !state.Board.NameHasInfirmary[figure.Tile] && !BotGameState.IsWaiting(figure);
        }

        // The chance that side, about to move, can force a figure onto the goal
        private double RaceChance(BotGameState state, int side, int moves)
        {
            if (state.IsOver) { return state.Winner == side ? 1 : 0; }
            if (state.MovementTurns < 1) { return 0; }
            if (CanReachGoal(state, side)) { return 1; }
            if (moves <= 0) { return 0; }

            double best = 0;
            Span<int> tiles = stackalloc int[64];
            for (int f = 0; f < state.Figures.Count && best < 0.999; f++)
            {
                BotFigure figure = state.Figures[f];
                if (!Runs(state, figure, side) || evaluator.DistanceToGoal(figure) > figure.Mp * (moves + 1)) { continue; }
                int count = state.ReachableTiles(figure, tiles);
                for (int i = 0; i < count && best < 0.999; i++)
                {
                    if (evaluator.DistanceToGoal(side, tiles[i]) > figure.Mp) { continue; }
                    BotGameState after = state.Clone();
                    if (after.Move(after.Figures[f], tiles[i]))
                    {
                        if (!after.IsOver) { after.EndTurn(); }
                        if (after.IsOver) { best = Math.Max(best, after.Winner == side ? 1 : 0); }
                        else if (CanReachGoal(after, side)) { best = Math.Max(best, DefendedChance(after, side, moves)); }
                    }
                    after.Release();
                }
            }
            return best;
        }

        // The same when the other side is about to answer a figure within reach of its goal: by
        // blocking the way, attacking that figure, or winning first. It picks whichever holds best.
        private double DefendedChance(BotGameState state, int side, int moves)
        {
            int defender = state.Turn;
            if (defender == side) { return 0; }
            if (state.MovementTurns > 0 && CanReachGoal(state, defender)) { return 0; }

            double chance = Answers(state, side, moves, true, 1);
            if (chance < 0.01 || state.ExternalUsed) { return chance; }

            // An External Move first, then the step
            Span<int> externals = stackalloc int[128];
            int count = Externals(state, defender, externals);
            for (int i = 0; i < count && chance >= 0.01; i++)
            {
                BotGameState after = state.Clone();
                if (Apply(after, externals[i])) { chance = after.IsOver ? (after.Winner == side ? chance : 0) : Answers(after, side, moves, false, chance); }
                after.Release();
            }
            return chance;
        }

        private double Answers(BotGameState state, int side, int moves, bool externalAfter, double chance)
        {
            chance = Answer(state, side, moves, externalAfter, -1, chance);
            if (state.MovementTurns < 1) { return chance; }
            int defender = state.Turn;
            Span<int> tiles = stackalloc int[64];
            for (int f = 0; f < state.Figures.Count; f++)
            {
                BotFigure figure = state.Figures[f];
                if (figure.Removed || figure.Owner != defender || state.Board.NameHasInfirmary[figure.Tile] || BotGameState.IsWaiting(figure)) { continue; }
                int count = state.ReachableTiles(figure, tiles);
                for (int i = 0; i < count && chance >= 0.01; i++)
                {
                    BotGameState after = state.Clone();
                    if (after.Move(after.Figures[f], tiles[i]))
                    {
                        chance = after.IsOver ? (after.Winner == side ? chance : 0) : Answer(after, side, moves, externalAfter, f, chance);
                    }
                    after.Release();
                }
            }
            return chance;
        }

        // The runner's chance once the defender has stepped (mover, -1 for none): the least of
        // ending the turn, an External Move, and attacking a figure that's within reach
        private double Answer(BotGameState state, int side, int moves, bool externalAfter, int mover, double chance)
        {
            chance = Math.Min(chance, AfterAnswer(state, side, moves));
            if (chance < 0.01) { return chance; }

            if (state.CanAttack)
            {
                ulong goal = BotBoard.Bit(BotEvaluator.TargetGoal(state.Board, side));
                for (int a = 0; a < state.Figures.Count; a++)
                {
                    BotFigure attacker = state.Figures[a];
                    if ((mover >= 0 && a != mover) || attacker.Removed || attacker.Owner == side || !attacker.AbleToFight || state.Board.ParentHasBench[attacker.Tile]) { continue; }
                    foreach (int tile in state.Board.Adjacent[attacker.Tile])
                    {
                        BotFigure runner = state.EnemyAt(tile, attacker.Owner);
                        if (runner == null || !Reaches(state, runner, side, goal) || !state.CanAttackWith(attacker, runner)) { continue; }
                        chance = Math.Min(chance, FightChance(state, a, runner.Index, side, moves));
                        if (chance < 0.01) { return chance; }
                    }
                }
            }

            if (!externalAfter || state.ExternalUsed) { return chance; }
            Span<int> externals = stackalloc int[128];
            int count = Externals(state, state.Turn, externals);
            for (int i = 0; i < count && chance >= 0.01; i++)
            {
                BotGameState after = state.Clone();
                if (Apply(after, externals[i])) { chance = after.IsOver ? (after.Winner == side ? chance : 0) : Math.Min(chance, AfterAnswer(after, side, moves)); }
                after.Release();
            }
            return chance;
        }

        private double AfterAnswer(BotGameState state, int side, int moves)
        {
            BotGameState after = state.Clone();
            after.EndTurn();
            double chance = RaceChance(after, side, moves - 1);
            after.Release();
            return chance;
        }

        // The defender attacks the runner, both mixing their fight moves as well as they can
        private double FightChance(BotGameState state, int attacker, int runner, int side, int moves)
        {
            Span<int> attackerSlots = stackalloc int[3], runnerSlots = stackalloc int[3];
            int rows = state.UsableFightMoves(state.Figures[attacker], attackerSlots);
            int columns = state.UsableFightMoves(state.Figures[runner], runnerSlots);
            if (rows == 0 || columns == 0) { return 1; }
            Span<double> payoff = stackalloc double[9];
            Span<double> odds = stackalloc double[3];
            BotGameState after = state.Clone();
            bool ok = true;
            for (int r = 0; r < rows && ok; r++)
            {
                for (int c = 0; c < columns && ok; c++)
                {
                    if (r + c > 0) { after.CopyFrom(state); }
                    ok = after.Fight(after.Figures[attacker], after.Figures[runner], attackerSlots[r], runnerSlots[c], evaluator.Push);
                    payoff[r * columns + c] = ok ? -RaceChance(after, side, moves - 1) : 0;
                }
            }
            after.Release();
            return ok ? -SolveZeroSum(payoff, rows, columns, odds) : 1;
        }
        #endregion

        #region Fights
        // A fight is a guessing game: both sides pick at the same time, so each mixes its moves the
        // way that does best against the other's best answer. Its value to side, judging each
        // outcome as it stands. NaN if either figure has no usable move.
        private double StaticFight(BotGameState state, BotFigure attacker, BotFigure defender, int side)
        {
            return FightAhead(state, attacker.Index, defender.Index, side, 0);
        }

        // A fight further on in the search: mixes chosen by how each outcome looks as it stands, then
        // only the outcomes likely under those get looked at further. Trying all nine every time
        // would leave no time for looking further ahead.
        private double LikelyFightAhead(BotGameState state, int attacker, int defender, int side, int steps)
        {
            Span<int> attackerSlots = stackalloc int[3], defenderSlots = stackalloc int[3];
            int attackerCount = state.UsableFightMoves(state.Figures[attacker], attackerSlots);
            int defenderCount = state.UsableFightMoves(state.Figures[defender], defenderSlots);
            if (attackerCount == 0 || defenderCount == 0) { return double.NaN; }

            // payoff[attacker's move, defender's], from the attacker's side
            int owner = state.Figures[attacker].Owner;
            Span<double> payoff = stackalloc double[9], flipped = stackalloc double[9];
            BotGameState after = state.Clone();
            bool ok = true;
            for (int a = 0; a < attackerCount && ok; a++)
            {
                for (int d = 0; d < defenderCount && ok; d++)
                {
                    if (a + d > 0) { after.CopyFrom(state); }
                    ok = after.Fight(after.Figures[attacker], after.Figures[defender], attackerSlots[a], defenderSlots[d], evaluator.Push);
                    double value = evaluator.Evaluate(after, owner);
                    payoff[a * defenderCount + d] = value;
                    flipped[d * attackerCount + a] = -value;
                }
            }
            Span<double> attackerOdds = stackalloc double[3], defenderOdds = stackalloc double[3];
            double total = 0, weight = 0;
            if (ok)
            {
                SolveZeroSum(payoff, attackerCount, defenderCount, attackerOdds);
                SolveZeroSum(flipped, defenderCount, attackerCount, defenderOdds);
            }
            for (int a = 0; a < attackerCount && ok; a++)
            {
                for (int d = 0; d < defenderCount && ok; d++)
                {
                    double chance = attackerOdds[a] * defenderOdds[d];
                    if (chance < 0.1) { continue; }
                    after.CopyFrom(state);
                    after.Fight(after.Figures[attacker], after.Figures[defender], attackerSlots[a], defenderSlots[d], evaluator.Push);
                    double value = AfterTurn(after, side, steps, double.MinValue, double.MaxValue);
                    if (double.IsNaN(value)) { ok = false; }
                    total += chance * value;
                    weight += chance;
                }
            }
            after.Release();
            return ok && weight > 0 ? total / weight : double.NaN;
        }

        // Every outcome looked at that many steps further; also NaN when time runs out
        private double FightAhead(BotGameState state, int attacker, int defender, int side, int steps)
        {
            Span<int> attackerSlots = stackalloc int[3], defenderSlots = stackalloc int[3];
            int attackerCount = state.UsableFightMoves(state.Figures[attacker], attackerSlots);
            int defenderCount = state.UsableFightMoves(state.Figures[defender], defenderSlots);
            if (attackerCount == 0 || defenderCount == 0) { return double.NaN; }

            bool sideAttacks = state.Figures[attacker].Owner == side;
            int rows = sideAttacks ? attackerCount : defenderCount, columns = sideAttacks ? defenderCount : attackerCount;
            Span<double> payoff = stackalloc double[9];
            BotGameState after = state.Clone();
            bool ok = true;
            for (int r = 0; r < rows && ok; r++)
            {
                for (int c = 0; c < columns && ok; c++)
                {
                    if (r + c > 0) { after.CopyFrom(state); }
                    ok = after.Fight(after.Figures[attacker], after.Figures[defender], attackerSlots[sideAttacks ? r : c], defenderSlots[sideAttacks ? c : r], evaluator.Push);
                    if (!ok) { break; }
                    double value = steps > 0 ? AfterTurn(after, side, steps, double.MinValue, double.MaxValue) : evaluator.Evaluate(after, side);
                    if (double.IsNaN(value)) { ok = false; }
                    payoff[r * columns + c] = value;
                }
            }
            after.Release();
            if (!ok) { return double.NaN; }
            Span<double> odds = stackalloc double[3];
            return SolveZeroSum(payoff, rows, columns, odds);
        }

        // The fight's value to the bot, and the bot's mix over its usable move slots
        public double FightValue(BotGameState state, BotFigure attacker, BotFigure defender, out (List<int> slots, double[] odds) myMix)
        {
            return FightValue(state, attacker, defender, 0, false, out myMix);
        }

        // A fight in a live battle: the same guessing game, with the opponent's next turn looked at
        // too when it's theirs. Only that far: looking further makes the bot settle on one move
        // more often, which is easier to predict. Unlike in planning, big hits cost extra, and so
        // does wasting a block on a small one (WeighBigHits)
        public double BattleValue(BotGameState state, BotFigure attacker, BotFigure defender, out (List<int> slots, double[] odds) myMix)
        {
            searchClock = null;     // short enough to always finish
            return FightValue(state, attacker, defender, attacker.Owner == me ? 1 : 0, true, out myMix);
        }

        private double FightValue(BotGameState state, BotFigure attacker, BotFigure defender, int steps, bool live, out (List<int> slots, double[] odds) myMix)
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
                if (after.Fight(after.Figures[attacker.Index], after.Figures[defender.Index], attackerSlot, defenderSlot, evaluator.Push))
                {
                    payoff[i, j] = AfterTurn(after, me, steps, double.MinValue, double.MaxValue);
                    if (live) { healthLost[i, j] = HealthShareLost(state, mine, after.Figures[mine.Index]); }
                }
                else { legal = false; }
                after.Release();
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

        // The row player's best mix in a zero-sum game, and what it guarantees
        public static double[] SolveZeroSum(double[,] payoff, out double value)
        {
            int rows = payoff.GetLength(0), columns = payoff.GetLength(1);
            Span<double> flat = stackalloc double[rows * columns];
            for (int r = 0; r < rows; r++) { for (int c = 0; c < columns; c++) { flat[r * columns + c] = payoff[r, c]; } }
            double[] odds = new double[rows];
            value = SolveZeroSum(flat, rows, columns, odds);
            return odds;
        }

        // Exact, for up to 3 by 3: some best mix always makes the opponent indifferent between as
        // many of their moves as it uses itself, so it's enough to try every such mix (one move,
        // two against two, three against three) and keep the one that guarantees the most
        private static double SolveZeroSum(Span<double> payoff, int rows, int columns, Span<double> odds)
        {
            double best = double.MinValue;
            Span<double> mix = stackalloc double[3];

            for (int r = 0; r < rows; r++)
            {
                mix.Clear();
                mix[r] = 1;
                Try(payoff, rows, columns, mix, odds, ref best);
            }

            for (int r1 = 0; r1 < rows; r1++)
            {
                for (int r2 = r1 + 1; r2 < rows; r2++)
                {
                    for (int c1 = 0; c1 < columns; c1++)
                    {
                        for (int c2 = c1 + 1; c2 < columns; c2++)
                        {
                            double a = payoff[r1 * columns + c1] - payoff[r1 * columns + c2], b = payoff[r2 * columns + c1] - payoff[r2 * columns + c2];
                            if (a * b >= 0) { continue; }       // no mix of the two evens these out
                            mix.Clear();
                            mix[r1] = b / (b - a);
                            mix[r2] = 1 - mix[r1];
                            Try(payoff, rows, columns, mix, odds, ref best);
                        }
                    }
                }
            }

            if (rows == 3 && columns == 3)
            {
                // The mix giving equal results against all three: at right angles to both differences
                double x1 = payoff[0] - payoff[1], x2 = payoff[3] - payoff[4], x3 = payoff[6] - payoff[7];
                double y1 = payoff[0] - payoff[2], y2 = payoff[3] - payoff[5], y3 = payoff[6] - payoff[8];
                double m1 = x2 * y3 - x3 * y2, m2 = x3 * y1 - x1 * y3, m3 = x1 * y2 - x2 * y1;
                double sum = m1 + m2 + m3;
                if (Math.Abs(sum) > 1e-12)
                {
                    mix[0] = m1 / sum;
                    mix[1] = m2 / sum;
                    mix[2] = m3 / sum;
                    if (mix[0] >= 0 && mix[1] >= 0 && mix[2] >= 0) { Try(payoff, rows, columns, mix, odds, ref best); }
                }
            }
            return best;
        }

        private static void Try(Span<double> payoff, int rows, int columns, Span<double> mix, Span<double> odds, ref double best)
        {
            double worst = double.MaxValue;
            for (int c = 0; c < columns; c++)
            {
                double total = 0;
                for (int r = 0; r < rows; r++) { if (mix[r] != 0) { total += mix[r] * payoff[r * columns + c]; } }
                if (total < worst) { worst = total; }
            }
            if (worst <= best) { return; }
            best = worst;
            for (int r = 0; r < rows; r++) { odds[r] = mix[r]; }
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
