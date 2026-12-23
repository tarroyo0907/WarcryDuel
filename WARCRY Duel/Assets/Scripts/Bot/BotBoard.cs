using System.Collections.Generic;

namespace WarcryBot
{
    // The tiles and how they connect. Built once per match and shared by every copy of the game.
    public sealed class BotBoard
    {
        public readonly string[] Names;
        public readonly int[][] Adjacent;           // Tile.AccessibleTiles, in order
        public readonly bool[] NameHasInfirmary;    // the selection check
        public readonly bool[] ParentHasBench;      // bench slots and the infirmary: no attacks or External Moves from here
        public readonly int[][] Bench;              // [player 1 or 2] -> its bench's 8 children in order
        public readonly int Player1Goal, Player2Goal;

        public int TileCount { get { return Names.Length; } }

        // Sets of tiles as one bit each, which is what makes the search fast: a step in every
        // direction from any set of tiles is a handful of table lookups
        public readonly ulong InfirmaryMask, BenchMask;     // NameHasInfirmary, ParentHasBench
        private readonly ulong[] stepsOut, stepsIn;         // [byte of the set, value of that byte]
        private const int Bytes = 8;

        public static ulong Bit(int tile) { return 1UL << tile; }

        // Every tile one step from any of these, and every tile these can be stepped onto from
        public ulong StepsFrom(ulong tiles) { return Spread(stepsOut, tiles); }
        public ulong StepsInto(ulong tiles) { return Spread(stepsIn, tiles); }

        private static ulong Spread(ulong[] table, ulong tiles)
        {
            ulong result = 0;
            for (int row = 0; tiles != 0; row += 256, tiles >>= 8) { result |= table[row + (int)(tiles & 255)]; }
            return result;
        }

        private static ulong[] SpreadTable(ulong[] perTile)
        {
            ulong[] table = new ulong[Bytes * 256];
            for (int row = 0; row < Bytes; row++)
            {
                for (int value = 1; value < 256; value++)
                {
                    for (int bit = 0; bit < 8; bit++)
                    {
                        if ((value & (1 << bit)) != 0 && row * 8 + bit < perTile.Length) { table[row * 256 + value] |= perTile[row * 8 + bit]; }
                    }
                }
            }
            return table;
        }

        public BotBoard(string[] names, string[] parentNames, int[][] adjacent, int[] player1Bench, int[] player2Bench)
        {
            Names = names;
            Adjacent = adjacent;
            Bench = new int[][] { null, player1Bench, player2Bench };

            NameHasInfirmary = new bool[names.Length];
            ParentHasBench = new bool[names.Length];
            Player1Goal = Player2Goal = -1;
            for (int i = 0; i < names.Length; i++)
            {
                NameHasInfirmary[i] = names[i].Contains("Infirmary");
                ParentHasBench[i] = parentNames[i] != null && parentNames[i].Contains("Bench");
                if (names[i] == "PlayerOneGoalSpace") { Player1Goal = i; }
                if (names[i] == "PlayerTwoGoalSpace") { Player2Goal = i; }
            }

            if (names.Length > 64) { throw new System.ArgumentException("The bot's tile sets hold 64 tiles; this board has " + names.Length); }
            ulong[] outOf = new ulong[names.Length], into = new ulong[names.Length];
            for (int i = 0; i < names.Length; i++)
            {
                if (NameHasInfirmary[i]) { InfirmaryMask |= Bit(i); }
                if (ParentHasBench[i]) { BenchMask |= Bit(i); }
                foreach (int next in adjacent[i]) { outOf[i] |= Bit(next); into[next] |= Bit(i); }
            }
            stepsOut = SpreadTable(outOf);
            stepsIn = SpreadTable(into);
        }

        public int IndexOf(string name)
        {
            for (int i = 0; i < Names.Length; i++)
            {
                if (Names[i] == name) { return i; }
            }
            return -1;
        }

        // Names repeat across the two benches, so say which one
        public string Describe(int tile)
        {
            if (tile < 0) { return "(none)"; }
            for (int p = 1; p <= 2; p++)
            {
                if (System.Array.IndexOf(Bench[p], tile) >= 0) { return $"P{p} {Names[tile]}"; }
            }
            return Names[tile];
        }
    }
}
