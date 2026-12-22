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

        // Scratch space for the searches below, one set per thread so planning can run off the
        // main thread. Marks use a counter instead of being cleared each time.
        [ThreadStatic] private static int[] seenStamp;
        [ThreadStatic] private static int[] seenSteps;
        [ThreadStatic] private static int[] queueBuffer;
        [ThreadStatic] private static int stamp;

        public double Evaluate(BotGameState state, int me)
        {
            if (state.Winner == me) { return W.Win; }
            if (state.IsOver) { return -W.Win; }

            int count = board.TileCount;
            if (seenStamp == null || seenStamp.Length < count)
            {
                seenStamp = new int[count];
                seenSteps = new int[count];
                queueBuffer = new int[count];
            }

            BotFigure[] occupant = new BotFigure[count];
            foreach (BotFigure figure in state.Figures)
            {
                if (!figure.Removed && figure.Tile >= 0) { occupant[figure.Tile] = figure; }
            }

            // Where the player about to move can step this turn: they win if that includes the
            // goal, and threaten any free spawn point of the other player's it includes
            int mover = state.Turn;
            int waiting = BotGameState.Other(mover);
            bool[] moverReach = new bool[count];
            if (state.MovementTurns > 0)
            {
                foreach (BotFigure figure in state.Figures)
                {
                    if (figure.Removed || figure.Owner != mover || figure.Spawnable) { continue; }
                    if (board.NameHasInfirmary[figure.Tile] || BotGameState.IsWaiting(figure)) { continue; }
                    Reach(figure, occupant, moverReach);
                }
            }
            if (moverReach[TargetGoal(board, mover)]) { return mover == me ? W.WinNextMove : -W.WinNextMove; }

            double score = 0;
            double[] strength = new double[3];
            int[] threats = new int[3];
            int[] guards = new int[3];
            bool[] runner = new bool[3];
            bool[] reach = new bool[count];
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed) { continue; }
                double sign = figure.Owner == me ? 1 : -1;
                int turns = TurnsToGoal(figure, occupant);
                score += sign * FigureValue(state, figure, turns);
                strength[figure.Owner] += Strength(figure);
                if (figure.Owner == mover && turns == 2 && !board.ParentHasBench[figure.Tile]) { score += sign * W.TwoTurnThreat; }
                if (figure.Owner == waiting && turns == 2 && !board.ParentHasBench[figure.Tile] && !BotGameState.IsWaiting(figure)) { runner[figure.Owner] = true; }

                if (figure.Spawnable || board.ParentHasBench[figure.Tile]) { continue; }
                int ownGoal = OwnGoal(board, figure.Owner);
                if (figure.Tile == ownGoal) { score += sign * W.GoalSitter; }
                if (Array.IndexOf(board.Adjacent[ownGoal], figure.Tile) >= 0 || Array.IndexOf(board.Adjacent[figure.Tile], ownGoal) >= 0)
                {
                    guards[figure.Owner]++;
                }

                // A figure of the waiting player that could reach the goal on its next move
                if (figure.Owner == waiting)
                {
                    Array.Clear(reach, 0, count);
                    Reach(figure, occupant, reach);
                    if (reach[TargetGoal(board, figure.Owner)]) { threats[figure.Owner]++; }
                }
            }

            // The share of all the strength in play: the same trade is worth more to whoever is
            // ahead, since it brings them closer to having the board to themselves
            int other = BotGameState.Other(me);
            score += W.Lead * (strength[me] - strength[other]) / (strength[me] + strength[other] + 1);

            score += W.Knockout * (state.KnockedOut[other] - state.KnockedOut[me]);

            for (int player = 1; player <= 2; player++)
            {
                double sign = player == me ? 1 : -1;
                score -= sign * SpawnPenalty(state, player, occupant, player == waiting ? moverReach : null);
                if (threats[player] == 1) { score += sign * W.OneThreat; }
                else if (threats[player] >= 2) { score += sign * W.TwoThreats; }
                if (runner[player]) { score += sign * W.Runner; }
                score += sign * W.Guard * Math.Min(guards[player], 2);
            }
            return score;
        }

        // A unit's fighting strength: none for a rock or a unit in the infirmary
        private double Strength(BotFigure figure)
        {
            if (figure.Spawnable || board.NameHasInfirmary[figure.Tile]) { return 0; }
            double share = Math.Max(0, figure.Hp) / (double)Math.Max(1, figure.MaxHp);
            return W.Figure + W.Health * Math.Sqrt(share);
        }

        // Marks every tile the figure could move to this turn: within its movement points,
        // through and onto free tiles only (Figurine.GetPossiblePositions)
        private void Reach(BotFigure figure, BotFigure[] occupant, bool[] marks)
        {
            int mark = ++stamp;
            int head = 0, tail = 0;
            queueBuffer[tail++] = figure.Tile;
            seenStamp[figure.Tile] = mark;
            seenSteps[figure.Tile] = 0;
            while (head < tail)
            {
                int tile = queueBuffer[head++];
                if (seenSteps[tile] >= figure.Mp) { continue; }
                foreach (int next in board.Adjacent[tile])
                {
                    if (seenStamp[next] == mark || occupant[next] != null) { continue; }
                    seenStamp[next] = mark;
                    seenSteps[next] = seenSteps[tile] + 1;
                    marks[next] = true;
                    queueBuffer[tail++] = next;
                }
            }
        }

        // Whether an enemy could step onto the tile with one move if the unit on it weren't there
        private bool EnemyCouldTake(BotGameState state, int player, int tile, BotFigure[] occupant)
        {
            BotFigure holder = occupant[tile];
            occupant[tile] = null;
            bool[] reach = new bool[occupant.Length];
            foreach (BotFigure figure in state.Figures)
            {
                if (figure.Removed || figure.Owner == player || figure.Spawnable || figure.Tile < 0) { continue; }
                if (board.ParentHasBench[figure.Tile] || BotGameState.IsWaiting(figure)) { continue; }
                Reach(figure, occupant, reach);
                if (reach[tile]) { break; }
            }
            occupant[tile] = holder;
            return reach[tile];
        }

        // Occupied spawn points keep the bench from coming out: by the player's own figures or
        // rock, or worse, by the opponent's. Worse the more units are waiting on the bench.
        // A free spawn point the opponent can step onto with their next move (opponentReach,
        // when it's their move) counts nearly as much: giving up the lane in front of it lets them in.
        private double SpawnPenalty(BotGameState state, int player, BotFigure[] occupant, bool[] opponentReach)
        {
            int benchUnits = 0;
            foreach (BotFigure figure in state.Figures)
            {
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
                BotFigure figure = occupant[tile];
                if (figure != null)
                {
                    blocked++;
                    if (figure.Owner != player) { penalty += enemyThere; }
                    else { penalty += W.HoldThreatenedSpawn && EnemyCouldTake(state, player, tile, occupant) ? perSpawn : ownThere; }

                    // Every hit on an enemy blocker is progress toward freeing the spawn point
                    if (figure.Owner != player && !figure.Spawnable)
                    {
                        penalty += W.BlockerHealth * Math.Max(0, figure.Hp) / Math.Max(1, figure.MaxHp);
                    }
                }
                else if (opponentReach != null && opponentReach[tile])
                {
                    penalty += enemyThere * W.SpawnThreatFactor + W.BlockerHealth * W.SpawnLostHealth;
                }
            }
            if (blocked > 0 && blocked == spawnPoints[player].Length) { penalty += W.BothSpawnsBlocked; }
            return penalty;
        }

        // Moves the figure needs to reach the goal, walking only through free tiles, so
        // figures standing in the way count. Large when it can't get there at all. A figure on
        // the goal itself only adds a turn: it can be attacked or knocked off, so it doesn't
        // shut the goal for good.
        private int TurnsToGoal(BotFigure figure, BotFigure[] occupant)
        {
            const int Never = 9;
            if (figure.Spawnable || figure.Mp <= 0 || board.NameHasInfirmary[figure.Tile]) { return Never; }

            int goal = TargetGoal(board, figure.Owner);
            int mark = ++stamp;
            int head = 0, tail = 0;
            queueBuffer[tail++] = figure.Tile;
            seenStamp[figure.Tile] = mark;
            seenSteps[figure.Tile] = 0;
            while (head < tail)
            {
                int tile = queueBuffer[head++];
                if (tile == goal) { return (seenSteps[tile] + figure.Mp - 1) / figure.Mp + (occupant[goal] != null ? 1 : 0); }
                foreach (int next in board.Adjacent[tile])
                {
                    if (seenStamp[next] == mark || (occupant[next] != null && next != goal)) { continue; }
                    seenStamp[next] = mark;
                    seenSteps[next] = seenSteps[tile] + 1;
                    queueBuffer[tail++] = next;
                }
            }
            return Never;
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
