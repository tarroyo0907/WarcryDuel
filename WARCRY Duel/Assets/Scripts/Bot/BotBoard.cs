using System.Collections.Generic;

namespace WarcryBot
{
    // The tiles and how they connect. Built once per match and shared by every copy of the game.
    public sealed class BotBoard
    {
        public readonly string[] Names;
        public readonly int[] NameKey;              // tiles with the same name share a key
        public readonly int[][] Adjacent;           // Tile.AccessibleTiles, in order
        public readonly bool[] NameHasBench;        // the attack check: a bench slot's name contains "Bench"
        public readonly bool[] NameHasInfirmary;    // the selection check
        public readonly bool[] ParentHasBench;      // the External Move check: bench slots and the infirmary
        public readonly int[][] Bench;              // [player 1 or 2] -> its bench's 8 children in order
        public readonly int Player1Goal, Player2Goal;

        public int TileCount { get { return Names.Length; } }

        public BotBoard(string[] names, string[] parentNames, int[][] adjacent, int[] player1Bench, int[] player2Bench)
        {
            Names = names;
            Adjacent = adjacent;
            Bench = new int[][] { null, player1Bench, player2Bench };

            NameKey = new int[names.Length];
            NameHasBench = new bool[names.Length];
            NameHasInfirmary = new bool[names.Length];
            ParentHasBench = new bool[names.Length];
            Dictionary<string, int> keys = new Dictionary<string, int>();
            Player1Goal = Player2Goal = -1;
            for (int i = 0; i < names.Length; i++)
            {
                if (!keys.TryGetValue(names[i], out int key))
                {
                    key = keys.Count;
                    keys[names[i]] = key;
                }
                NameKey[i] = key;
                NameHasBench[i] = names[i].Contains("Bench");
                NameHasInfirmary[i] = names[i].Contains("Infirmary");
                ParentHasBench[i] = parentNames[i] != null && parentNames[i].Contains("Bench");
                if (names[i] == "PlayerOneGoalSpace") { Player1Goal = i; }
                if (names[i] == "PlayerTwoGoalSpace") { Player2Goal = i; }
            }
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
