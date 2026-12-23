using System;
using System.Collections.Generic;
using SE = FigurineEffect.StatusEffects;

namespace WarcryBot
{
    // Scores a position for one player: how good it looks, in rough points. Called on the
    // position at the start of a turn, once the previous turn has fully played out.
    // The weights are a first guess, meant to be tuned once bots play each other.
    public sealed class BotEvaluator
    {
        public sealed class Weights
        {
            public double Win = 100000;
            public double WinLater = 90000;        // a win the search finds on the bot's next turn: good, but never as good as winning now
            public double WinNextMove = 50000;     // the player about to move can step onto the goal
            public double Figure = 100;            // a figure in play (on the board or bench)
            public double OnBoard = 45;            // extra for being out on the board rather than on the bench
            public double SpawnBlocked = 25;       // one of the player's spawn points is occupied...
            public double SpawnBlockedPerBenchUnit = 15;   // ...plus this per unit waiting on the bench
            public double BothSpawnsBlocked = 120; // extra when nothing can come out at all
            public double EnemyOnSpawnFactor = 2;  // an enemy on a spawn point is worse than a friend there
            public double EnemyBlockPerBenchUnit = 45;     // ...and worse still per unit it's keeping on the bench
            public double SpawnThreatFactor = 0.75; // the opponent, about to move, can reach a free spawn point
            public double Health = 100;            // for a full health bar; each point lost costs more the lower it gets
            public double BlockerHealth = 150;     // an enemy on one of the player's spawn points, per full health bar it has left
            public double NoMove = 60;             // ending a turn without moving when a move was possible
            public double Repeat = 40;             // per recent time the bot ended its turn with its units standing on these same tiles
            public double Rock = 5;
            public double Knockout = 80;           // per unit knocked out during the search. With two units already in the infirmary a third pushes one back out at full health, so the material alone says a knockout gains almost nothing
            public double TurnsToGoal = 25;        // per turn of walking saved toward the enemy goal
            public double StepToGoal = 3;          // per tile closer, to break ties within a turn
            public double OneThreat = 120;         // a figure that can reach the goal on its next move
            public double TwoTurnThreat = 150;     // the player about to move has a figure two moves from the goal
            public double Runner = 60;             // the player who just moved has a figure two moves from the goal: the other must spend turns answering it
            public double TwoThreats = 600;        // two or more: hard to block both
            public double Guard = 20;              // a figure on a tile next to its own goal (up to two)
            public double GoalSitter = 60;         // a figure standing on its own goal
            public double BuffStack = 4;           // a buff or debuff with no price of its own below
            public double EffectHits = 1;          // hits a stack of Attack Up, Defense Up or Defense Down is expected to change (0: flat price instead)
            public double LifestealStack = 8;
            public double DebuffStack = 6;
            public double WaitPenalty = 15;
            public double CooldownTurn = 2;
            public double Lead = 600;              // for having all the strength in play: even trades help whoever is ahead
            public double BigHit = 60;             // picking a move in a live fight: extra cost of losing a full health bar, by the square of the share lost
            public double BaitedBlock = 10;        // same: a block spent on a lesser hit while their big one stays ready, per full health bar that one takes
            public bool GuardSpawnFromFront = true; // its own unit on its spawn point (bench not empty) costs more than leaving it open...
            public bool HoldThreatenedSpawn = true; // ...unless an enemy could step onto it the moment that unit left
            public double SpawnLostHealth = 0.75;   // share of BlockerHealth added to a free spawn point the opponent can reach: they'd have to be fought off it
        }

        public readonly Weights W;
        private readonly BotBoard board;
        private readonly int[][] distanceToGoal;   // [player] -> walking distance from each tile to the goal that player is heading for
        private readonly int[][] spawnPoints;      // [player] -> the board tiles that player's bench leads onto
        private readonly ulong[] guardTiles;       // [player] -> the tiles next to their own goal
        public readonly PushChooser Push;          // PushAway, made once
        private const int Far = 99;

        public BotEvaluator(BotBoard board, Weights weights = null)
        {
            this.board = board;
            W = weights ?? new Weights();
            distanceToGoal = new int[3][];
            distanceToGoal[1] = DistancesTo(board.Player2Goal);
            distanceToGoal[2] = DistancesTo(board.Player1Goal);
            spawnPoints = new int[3][];
            spawnPoints[1] = SpawnPointsOf(1);
            spawnPoints[2] = SpawnPointsOf(2);
            guardTiles = new ulong[3];
            for (int player = 1; player <= 2; player++)
            {
                ulong goal = BotBoard.Bit(OwnGoal(board, player));
                guardTiles[player] = board.StepsFrom(goal) | board.StepsInto(goal);
            }
            Push = PushAway;
        }

        private int[] SpawnPointsOf(int player)
        {
            List<int> tiles = new List<int>();
            foreach (int slot in board.Bench[player])
            {
                foreach (int next in board.Adjacent[slot])
                {
                    if (!board.ParentHasBench[next] && !tiles.Contains(next)) { tiles.Add(next); }
                }
            }
            return tiles.ToArray();
        }

        public static int TargetGoal(BotBoard board, int player) { return player == 1 ? board.Player2Goal : board.Player1Goal; }
        public static int OwnGoal(BotBoard board, int player) { return player == 1 ? board.Player1Goal : board.Player2Goal; }

        // Steps from each tile to the goal, ignoring figures in the way. Tiles link one way
        // (a bench slot leads to the spawn points, not back), so each tile is searched from itself.
        private int[] DistancesTo(int goal)
        {
            int count = board.TileCount;
            int[] result = new int[count];
            for (int start = 0; start < count; start++)
            {
                result[start] = Far;
                if (goal < 0) { continue; }
                int[] seen = new int[count];
                for (int i = 0; i < count; i++) { seen[i] = -1; }
                Queue<int> queue = new Queue<int>();
                queue.Enqueue(start);
                seen[start] = 0;
                while (queue.Count > 0)
                {
                    int tile = queue.Dequeue();
                    if (tile == goal) { result[start] = seen[tile]; break; }
                    foreach (int next in board.Adjacent[tile])
                    {
                        if (seen[next] >= 0) { continue; }
                        seen[next] = seen[tile] + 1;
                        queue.Enqueue(next);
                    }
                }
            }
            return result;
        }

        // Steps from a tile to the goal the player is heading for
        public int DistanceToGoal(int player, int tile)
        {
            return tile < 0 ? Far : distanceToGoal[player][tile];
        }

        public int DistanceToGoal(BotFigure figure)
        {
            return figure.Tile < 0 ? Far : distanceToGoal[figure.Owner][figure.Tile];
        }

        // Steps from every tile to one tile, walking only through free tiles: ring k holds the
        // tiles k steps away. Worked out backwards from the target, so one pass serves every figure.
        private const int MaxRings = 24;

        private int Rings(ulong target, ulong occupied, Span<ulong> rings)
        {
            rings[0] = target;
            ulong seen = target, edge = target;
            int count = 1;
            while (edge != 0 && count < MaxRings)
            {
                ulong ring = board.StepsInto(edge) & ~seen;
                if (ring == 0) { break; }
                rings[count++] = ring;
                seen |= ring;
                edge = ring & ~occupied;
            }
            return count;
        }

        private static int StepsIn(Span<ulong> rings, int count, int tile)
        {
            ulong bit = BotBoard.Bit(tile);
            for (int steps = 0; steps < count; steps++) { if ((rings[steps] & bit) != 0) { return steps; } }
            return Far;
        }

        public double Evaluate(BotGameState state, int me)
        {
            if (state.Winner == me) { return W.Win; }
            if (state.IsOver) { return -W.Win; }

            List<BotFigure> figures = state.Figures;
            ulong occupied = state.OccupiedTiles();
            int mover = state.Turn;
            int waiting = BotGameState.Other(mover);
            int moverGoal = TargetGoal(board, mover), waitingGoal = TargetGoal(board, waiting);
            bool moverGoalFree = (occupied & BotBoard.Bit(moverGoal)) == 0, waitingGoalFree = (occupied & BotBoard.Bit(waitingGoal)) == 0;
            Span<ulong> moverRings = stackalloc ulong[MaxRings], waitingRings = stackalloc ulong[MaxRings];
            int moverRingCount = Rings(BotBoard.Bit(moverGoal), occupied, moverRings);

            // The player about to move wins if they can step onto the goal this turn
            if (state.MovementTurns > 0 && moverGoalFree)
            {
                for (int i = 0; i < figures.Count; i++)
                {
                    BotFigure figure = figures[i];
                    if (figure.Removed || figure.Owner != mover || !CanStillMove(figure)) { continue; }
                    if (StepsIn(moverRings, moverRingCount, figure.Tile) <= figure.Mp) { return mover == me ? W.WinNextMove : -W.WinNextMove; }
                }
            }
            int waitingRingCount = Rings(BotBoard.Bit(waitingGoal), occupied, waitingRings);

            double score = 0;
            double myStrength = 0, theirStrength = 0;
            int threats = 0, moverGuards = 0, waitingGuards = 0;
            bool runner = false;
            double waitingSign = waiting == me ? 1 : -1;
            for (int i = 0; i < figures.Count; i++)
            {
                BotFigure figure = figures[i];
                if (figure.Removed) { continue; }
                bool isMover = figure.Owner == mover;
                double sign = figure.Owner == me ? 1 : -1;
                bool onBench = board.ParentHasBench[figure.Tile];

                // Moves the figure needs to reach the goal, so figures standing in the way count.
                // One on the goal itself only adds a turn: it can be attacked or knocked off, so
                // it doesn't shut the goal for good.
                int turns = Never, steps = Far;
                if (!figure.Spawnable && figure.Mp > 0 && !board.NameHasInfirmary[figure.Tile])
                {
                    steps = isMover ? StepsIn(moverRings, moverRingCount, figure.Tile) : StepsIn(waitingRings, waitingRingCount, figure.Tile);
                    if (steps < Far) { turns = (steps + figure.Mp - 1) / figure.Mp + ((isMover ? moverGoalFree : waitingGoalFree) ? 0 : 1); }
                }
                score += sign * FigureValue(state, figure, turns);
                if (figure.Owner == me) { myStrength += Strength(figure); } else { theirStrength += Strength(figure); }
                if (turns == 2 && !onBench)
                {
                    if (isMover) { score += sign * W.TwoTurnThreat; }
                    else if (!BotGameState.IsWaiting(figure)) { runner = true; }
                }

                if (figure.Spawnable || onBench) { continue; }
                if (figure.Tile == OwnGoal(board, figure.Owner)) { score += sign * W.GoalSitter; }
                if ((guardTiles[figure.Owner] & BotBoard.Bit(figure.Tile)) != 0) { if (isMover) { moverGuards++; } else { waitingGuards++; } }

                // A figure of the waiting player that could reach the goal on its next move
                if (!isMover && waitingGoalFree && steps <= figure.Mp) { threats++; }
            }

            // The share of all the strength in play: the same trade is worth more to whoever is
            // ahead, since it brings them closer to having the board to themselves
            int other = BotGameState.Other(me);
            score += W.Lead * (myStrength - theirStrength) / (myStrength + theirStrength + 1);

            score += W.Knockout * (state.KnockedOut[other] - state.KnockedOut[me]);

            score -= waitingSign * SpawnPenalty(state, waiting, occupied, state.MovementTurns > 0);
            score += waitingSign * SpawnPenalty(state, mover, occupied, false);
            if (threats == 1) { score += waitingSign * W.OneThreat; }
            else if (threats >= 2) { score += waitingSign * W.TwoThreats; }
            if (runner) { score += waitingSign * W.Runner; }
            score += waitingSign * W.Guard * (Math.Min(waitingGuards, 2) - Math.Min(moverGuards, 2));
            return score;
        }

        private const int Never = 9;        // turns to a goal that can't be reached

        private bool CanStillMove(BotFigure figure)
        {
            return !figure.Spawnable && figure.Tile >= 0 && !board.NameHasInfirmary[figure.Tile] && !BotGameState.IsWaiting(figure);
        }

        // A unit's fighting strength: none for a rock or a unit in the infirmary
        private double Strength(BotFigure figure)
        {
            if (figure.Spawnable || board.NameHasInfirmary[figure.Tile]) { return 0; }
            double share = Math.Max(0, figure.Hp) / (double)Math.Max(1, figure.MaxHp);
            return W.Figure + W.Health * Math.Sqrt(share);
        }

        // Whether one of the player's enemies could step onto the tile with one move, if nobody
        // stood on it. A unit still on the bench only counts with fromBench.
        private bool EnemyCouldTake(BotGameState state, int player, int tile, ulong occupied, bool fromBench)
        {
            Span<ulong> rings = stackalloc ulong[MaxRings];
            int count = Rings(BotBoard.Bit(tile), occupied, rings);
            for (int i = 0; i < state.Figures.Count; i++)
            {
                BotFigure figure = state.Figures[i];
                if (figure.Removed || figure.Owner == player || !CanStillMove(figure)) { continue; }
                if (!fromBench && board.ParentHasBench[figure.Tile]) { continue; }
                if (StepsIn(rings, count, figure.Tile) <= figure.Mp) { return true; }
            }
            return false;
        }

        // Occupied spawn points keep the bench from coming out: by the player's own figures or
        // rock, or worse, by the opponent's. Worse the more units are waiting on the bench.
        // A free spawn point the opponent can step onto with their next move (opponentMoves:
        // it's their move) counts nearly as much: giving up the lane in front of it lets them in.
        private double SpawnPenalty(BotGameState state, int player, ulong occupied, bool opponentMoves)
        {
            int benchUnits = 0;
            for (int i = 0; i < state.Figures.Count; i++)
            {
                BotFigure figure = state.Figures[i];
                if (figure.Removed || figure.Tile < 0) { continue; }
                if (figure.Owner == player && board.ParentHasBench[figure.Tile] && !board.NameHasInfirmary[figure.Tile]) { benchUnits++; }
            }

            // An enemy on the spawn point, worse the more units it keeps on the bench; one that
            // could step onto a free spawn point next move counts for most of that. The player's
            // own unit standing there, with units waiting to come out, always costs more than
            // leaving it open: guarding it from in front keeps the bench free. The exception is when
            // stepping off would hand it to an enemy: then holding it is the cheaper of the two.
            double perSpawn = W.SpawnBlocked + W.SpawnBlockedPerBenchUnit * benchUnits;
            double enemyThere = W.SpawnBlocked * W.EnemyOnSpawnFactor + W.EnemyBlockPerBenchUnit * benchUnits;
            double ownThere = benchUnits > 0 && W.GuardSpawnFromFront ? Math.Max(perSpawn, enemyThere * W.SpawnThreatFactor + W.SpawnBlocked) : perSpawn;
            double penalty = 0;
            int blocked = 0;
            foreach (int tile in spawnPoints[player])
            {
                BotFigure figure = null;
                if ((occupied & BotBoard.Bit(tile)) != 0)
                {
                    for (int i = 0; i < state.Figures.Count; i++)
                    {
                        if (state.Figures[i].Tile == tile && !state.Figures[i].Removed) { figure = state.Figures[i]; }
                    }
                }
                if (figure != null)
                {
                    blocked++;
                    if (figure.Owner != player) { penalty += enemyThere; }
                    else { penalty += W.HoldThreatenedSpawn && EnemyCouldTake(state, player, tile, occupied, false) ? perSpawn : ownThere; }

                    // Every hit on an enemy blocker is progress toward freeing the spawn point
                    if (figure.Owner != player && !figure.Spawnable)
                    {
                        penalty += W.BlockerHealth * Math.Max(0, figure.Hp) / Math.Max(1, figure.MaxHp);
                    }
                }
                else if (opponentMoves && EnemyCouldTake(state, player, tile, occupied, true))
                {
                    penalty += enemyThere * W.SpawnThreatFactor + W.BlockerHealth * W.SpawnLostHealth;
                }
            }
            if (blocked > 0 && blocked == spawnPoints[player].Length) { penalty += W.BothSpawnsBlocked; }
            return penalty;
        }

        private double FigureValue(BotGameState state, BotFigure figure, int turnsToGoal)
        {
            if (figure.Spawnable) { return W.Rock; }
            if (board.NameHasInfirmary[figure.Tile]) { return 0; }

            // Square root of the health share: a hit on a nearly knocked-out figure is worth more
            // than the same hit on a healthy one, so chipping away adds up toward a knockout
            double share = Math.Max(0, figure.Hp) / (double)Math.Max(1, figure.MaxHp);
            double value = W.Figure + W.Health * Math.Sqrt(share);
            if (!board.ParentHasBench[figure.Tile]) { value += W.OnBoard; }

            value += W.TurnsToGoal * Math.Max(0, 6 - turnsToGoal);
            int distance = DistanceToGoal(figure);
            if (distance < Far) { value += W.StepToGoal * Math.Max(0, 12 - distance); }

            for (int i = 0; i < figure.Buffs.Count; i++)
            {
                int stacks = figure.Buffs.ValueAt(i);
                int buff = figure.Buffs.KeyAt(i);
                double each = buff == (int)SE.Lifesteal ? W.LifestealStack : W.BuffStack;
                if (W.EffectHits > 0 && (buff == (int)SE.AttackUp || buff == (int)SE.DefenseUp)) { value += StatEffectValue(figure, buff, stacks); }
                else { value += each * stacks; }
            }
            for (int i = 0; i < figure.Debuffs.Count; i++)
            {
                if (figure.Debuffs.KeyAt(i) == (int)SE.Wait) { value -= W.WaitPenalty; }
                else
                {
                    bool priced = W.EffectHits > 0 && figure.Debuffs.KeyAt(i) == (int)SE.DefenseDown;
                    int stacks = figure.Debuffs.ValueAt(i);
                    value -= priced ? StatEffectValue(figure, (int)SE.DefenseDown, stacks) : W.DebuffStack * stacks;
                }
            }
            for (int slot = 0; slot < 3; slot++)
            {
                if (figure.Moves[slot] != null) { value -= W.CooldownTurn * figure.GetCooldown(slot); }
            }
            return value;
        }

        // What stacks are worth on later turns: the health they save, cost or take per hit, from
        // the real damage rules, so a change to a unit's stats or to the rules carries over.
        // Past three they count for a quarter: they rarely last long enough to matter.
        private double StatEffectValue(BotFigure figure, int effect, int stacks)
        {
            const double TypicalHealth = 20;       // of whoever the figure hits
            double hits = W.EffectHits * (Math.Min(stacks, 3) + 0.25 * Math.Max(0, stacks - 3));
            if (effect == (int)SE.AttackUp)
            {
                return hits * W.Health * (GameRules.AttackWithBuffs(figure.Atk, true) - figure.Atk) / TypicalHealth;
            }
            int defense = GameRules.Defense(figure.Def, effect == (int)SE.DefenseUp, effect == (int)SE.DefenseDown);
            return hits * W.Health * Math.Abs(defense - figure.Def) / Math.Max(1, figure.MaxHp);
        }

        // Pushback: send the enemy figure as far from the goal it's heading for as possible
        public int PushAway(BotGameState state, BotFigure pushed, List<int> options, int chooserPlayer)
        {
            int best = options[0];
            int bestDistance = -1;
            foreach (int tile in options)
            {
                int distance = distanceToGoal[pushed.Owner][tile];
                if (distance > bestDistance) { best = tile; bestDistance = distance; }
            }
            return best;
        }
    }
}
