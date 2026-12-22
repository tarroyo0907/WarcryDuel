using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

using Unity.Netcode;

using UnityEngine;

namespace WarcryBot
{
    // Reads the live match into a BotGameState, and compares two states. Server side only:
    // it reads the server's copy of the game.
    public static class BotSnapshot
    {
        private static BotBoard cachedBoard;
        private static Tile[] cachedTiles;
        private static int cachedBoardScene = -1;

        // The live Tile behind a board index, and back
        public static Tile TileAt(int index) { GetBoard(); return index >= 0 && index < cachedTiles.Length ? cachedTiles[index] : null; }
        public static int IndexOf(Tile tile) { GetBoard(); return Array.IndexOf(cachedTiles, tile); }

        private static readonly Dictionary<FigurineMove, BotMove> moveCache = new Dictionary<FigurineMove, BotMove>();

        #region Capture
        public static BotGameState Capture()
        {
            Multiplayer_GameManager gameManager = Multiplayer_GameManager.Instance;
            BotGameState state = new BotGameState { Board = GetBoard() };

            state.Turn = gameManager.GameBattleState == Multiplayer_GameManager.MultiplayerBattleState.PLAYERTWOTURN ? 2 : 1;
            state.TurnNumber = gameManager.currentTurn;
            state.MovementTurns = gameManager.MovementTurns;
            state.CanAttack = gameManager.CanAttack;
            state.ExternalUsed = gameManager.ExternalMoveUsedThisTurn;
            if (gameManager.gameWinner == "Player 1") { state.Winner = 1; }
            else if (gameManager.gameWinner == "Player 2") { state.Winner = 2; }

            // Spawn order, which is also the order figures subscribed to OnChangeTurn in
            List<Figurine> figurines = new List<Figurine>();
            foreach (GameObject gameObject in GameObject.FindGameObjectsWithTag("Figurine"))
            {
                Figurine figurine = gameObject.GetComponent<Figurine>();
                NetworkObject networkObject = gameObject.GetComponent<NetworkObject>();
                if (figurine == null || !figurine.enabled || networkObject == null || !networkObject.IsSpawned) { continue; }
                if (figurine.CurrentSpacePos == null) { continue; }
                figurines.Add(figurine);
            }
            figurines.Sort((a, b) => a.NetworkObjectId.CompareTo(b.NetworkObjectId));

            HashSet<ulong> teamUnits = new HashSet<ulong>();
            foreach (Multiplayer_Player player in new[] { gameManager.player1, gameManager.player2 })
            {
                if (player == null) { continue; }
                foreach (NetworkObjectReference reference in player.PlayerTeamUnits) { teamUnits.Add(reference.NetworkObjectId); }
            }

            Dictionary<Figurine, int> indexOf = new Dictionary<Figurine, int>();
            foreach (Figurine figurine in figurines)
            {
                BotFigure figure = ReadFigure(figurine, state.Board);
                figure.Index = state.Figures.Count;
                figure.TeamUnit = teamUnits.Contains(figurine.NetworkObjectId);
                indexOf[figurine] = figure.Index;
                state.Figures.Add(figure);
            }

            if (gameManager.player1 != null) { state.PlayerMoveEffects[1] = ReadDict(gameManager.player1.moveEffects); }
            if (gameManager.player2 != null) { state.PlayerMoveEffects[2] = ReadDict(gameManager.player2.moveEffects); }

            SectionManager sectionManager = UnityEngine.Object.FindFirstObjectByType<SectionManager>();
            FieldInfo defeatedField = typeof(SectionManager).GetField("defeatedFigurines", BindingFlags.Instance | BindingFlags.NonPublic);
            if (sectionManager != null && defeatedField != null && defeatedField.GetValue(sectionManager) is List<Figurine> defeated)
            {
                foreach (Figurine figurine in defeated)
                {
                    if (figurine != null && indexOf.TryGetValue(figurine, out int index)) { state.PendingDefeated.Add(index); }
                }
            }

            GameObject rockPrefab = Resources.Load<GameObject>("Spawnables/Rock_Spawnable");
            if (rockPrefab != null)
            {
                Figurine rock = rockPrefab.GetComponent<Figurine>();
                state.RockTemplate = ReadStats(rock);
            }
            return state;
        }

        public static BotBoard GetBoard()
        {
            int scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().handle;
            if (cachedBoard != null && cachedBoardScene == scene && cachedTiles.Length > 0 && cachedTiles[0] != null) { return cachedBoard; }

            Tile[] tiles = UnityEngine.Object.FindObjectsByType<Tile>(FindObjectsSortMode.None);
            Array.Sort(tiles, (a, b) => string.CompareOrdinal(Path(a.transform), Path(b.transform)));

            Dictionary<Tile, int> index = new Dictionary<Tile, int>();
            for (int i = 0; i < tiles.Length; i++) { index[tiles[i]] = i; }

            string[] names = new string[tiles.Length];
            string[] parents = new string[tiles.Length];
            int[][] adjacent = new int[tiles.Length][];
            for (int i = 0; i < tiles.Length; i++)
            {
                names[i] = tiles[i].name;
                parents[i] = tiles[i].transform.parent != null ? tiles[i].transform.parent.name : null;
                List<int> neighbours = new List<int>();
                foreach (Tile neighbour in tiles[i].AccessibleTiles)
                {
                    if (neighbour != null && index.TryGetValue(neighbour, out int n)) { neighbours.Add(n); }
                }
                adjacent[i] = neighbours.ToArray();
            }

            cachedTiles = tiles;
            cachedBoard = new BotBoard(names, parents, adjacent, ReadBench("Player 1 Bench", index), ReadBench("Player 2 Bench", index));
            cachedBoardScene = scene;
            return cachedBoard;
        }

        private static int[] ReadBench(string benchName, Dictionary<Tile, int> index)
        {
            Transform bench = GameObject.Find(benchName).transform;
            int[] slots = new int[bench.childCount];
            for (int i = 0; i < bench.childCount; i++)
            {
                Tile tile = bench.GetChild(i).GetComponent<Tile>();
                slots[i] = tile != null && index.TryGetValue(tile, out int n) ? n : -1;
            }
            return slots;
        }

        private static string Path(Transform transform)
        {
            string path = transform.name + "#" + transform.GetSiblingIndex().ToString("D3");
            for (Transform parent = transform.parent; parent != null; parent = parent.parent)
            {
                path = parent.name + "#" + parent.GetSiblingIndex().ToString("D3") + "/" + path;
            }
            return path;
        }

        private static BotFigure ReadFigure(Figurine figurine, BotBoard board)
        {
            BotFigure figure = ReadStats(figurine);
            figure.ObjectName = figurine.name;
            figure.Owner = int.Parse(figurine.Team.Replace("Player ", ""));
            figure.Hp = figurine.currentHealth;
            figure.Defeated = figurine.isDefeated;
            foreach (FigurineEffect.StatusEffects effect in figurine.freshEffects) { figure.FreshEffects |= 1 << (int)effect; }

            figure.Tile = IndexOf(figurine.CurrentSpacePos.GetComponent<Tile>());

            if (figurine.moveCooldowns != null)
            {
                FigurineMove[] moves = { figurine.move1, figurine.move2, figurine.move3 };
                for (int slot = 0; slot < 3; slot++)
                {
                    if (moves[slot] != null && figurine.moveCooldowns.TryGetValue(moves[slot], out int cooldown))
                    {
                        figure.SetCooldown(slot, cooldown);
                    }
                }
            }

            figure.Buffs = ReadDict(figurine.buffs);
            figure.Debuffs = ReadDict(figurine.debuffs);
            figure.Incoming = ReadIncoming(figurine.incomingEffect);
            return figure;
        }

        // The stats and moves, without position or state
        private static BotFigure ReadStats(Figurine figurine)
        {
            FigurineMove[] moves = { figurine.move1, figurine.move2, figurine.move3 };
            BotFigure figure = new BotFigure
            {
                Kind = figurine.figurineName,
                Hp = figurine.currentHealth,
                MaxHp = figurine.totalHealth,
                Atk = figurine.attackStat,
                Def = figurine.defenseStat,
                Mp = figurine.movementPoints,
                Spawnable = figurine.isSpawnable,
                AbleToFight = figurine.isAbleToFight,
                CanReceiveEffects = figurine.canReceiveEffects,
                LifestealAbility = figurine.ability != null && figurine.ability.abilityName == "Lifesteal",
                Moves = new BotMove[3],
                CooldownKey = new int[3],
                Cooldowns = new int[3]
            };
            for (int slot = 0; slot < 3; slot++)
            {
                figure.Moves[slot] = ToBotMove(moves[slot]);
                figure.CooldownKey[slot] = slot;
                for (int earlier = 0; earlier < slot; earlier++)
                {
                    if (moves[earlier] == moves[slot]) { figure.CooldownKey[slot] = earlier; break; }
                }
            }
            return figure;
        }

        public static BotMove ToBotMove(FigurineMove move)
        {
            if (move == null) { return null; }
            if (!moveCache.TryGetValue(move, out BotMove botMove))
            {
                botMove = new BotMove(move.moveName, move.moveType, move.moveCooldown);
                moveCache[move] = botMove;

                // A move the model has no rules for would act like the Empty Move in its predictions
                if (botMove.Id == MoveId.Unknown)
                {
                    Debug.LogWarning($"The bot's model doesn't know the move \"{move.moveName}\": add it to WarcryBot.MoveId and BotGameState.StartMove (or UseExternal)");
                }
            }
            return botMove;
        }

        private static BotIncoming ReadIncoming(FigurineEffect effect)
        {
            BotIncoming incoming = new BotIncoming();
            if (effect == null) { return incoming; }
            incoming.Damage = effect.IncomingDamage;
            incoming.Block = effect.BlockIncomingDamage;
            incoming.RemoveAllDebuffs = effect.RemoveAllDebuffs;
            CopyInto(effect.SelfBuffsToApply, incoming.SelfBuffs);
            CopyInto(effect.SelfDebuffsToApply, incoming.SelfDebuffs);
            CopyInto(effect.SelfBuffsToRemove, incoming.SelfBuffsRemove);
            CopyInto(effect.SelfDebuffsToRemove, incoming.SelfDebuffsRemove);
            CopyInto(effect.EnemyBuffsToApply, incoming.EnemyBuffs);
            CopyInto(effect.EnemyDebuffsToApply, incoming.EnemyDebuffs);
            CopyInto(effect.moveEffects, incoming.MoveEffects);
            return incoming;
        }

        private static void CopyInto<TKey>(Dictionary<TKey, int> source, EffectList target) where TKey : Enum
        {
            if (source == null) { return; }
            foreach (KeyValuePair<TKey, int> pair in source) { target.Add(Convert.ToInt32(pair.Key), pair.Value); }
        }

        // Reads the Dictionary's slots, freed ones included, so the copy orders new effects
        // the same way. Falls back to plain enumeration order if the internals aren't readable.
        public static StatusDict ReadDict<TKey>(Dictionary<TKey, int> source) where TKey : Enum
        {
            if (source == null) { return new StatusDict(); }
            try
            {
                StatusDict exact = ReadLayout(source);
                if (exact != null) { return exact; }
            }
            catch (Exception) { }

            StatusDict dict = new StatusDict();
            foreach (KeyValuePair<TKey, int> pair in source) { dict.Add(Convert.ToInt32(pair.Key), pair.Value); }
            return dict;
        }

        private static StatusDict ReadLayout<TKey>(Dictionary<TKey, int> source) where TKey : Enum
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            Type type = source.GetType();
            bool core = type.GetField("_entries", flags) != null;
            FieldInfo entriesField = type.GetField(core ? "_entries" : "entries", flags);
            FieldInfo countField = type.GetField(core ? "_count" : "count", flags);
            FieldInfo freeListField = type.GetField(core ? "_freeList" : "freeList", flags);
            FieldInfo freeCountField = type.GetField(core ? "_freeCount" : "freeCount", flags);
            if (entriesField == null || countField == null || freeListField == null || freeCountField == null) { return null; }

            int count = (int)countField.GetValue(source);
            int freeList = (int)freeListField.GetValue(source);
            int freeCount = (int)freeCountField.GetValue(source);
            Array entries = entriesField.GetValue(source) as Array;
            if (count == 0) { return new StatusDict(); }
            if (entries == null) { return null; }

            Type entryType = entries.GetType().GetElementType();
            FieldInfo keyField = entryType.GetField("key", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo valueField = entryType.GetField("value", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            FieldInfo nextField = entryType.GetField("next", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (keyField == null || valueField == null || nextField == null) { return null; }

            List<int> free = new List<int>();
            int slot = freeList;
            for (int i = 0; i < freeCount && slot >= 0 && slot < count; i++)
            {
                free.Add(slot);
                int next = (int)nextField.GetValue(entries.GetValue(slot));
                slot = core ? -3 - next : next;
            }

            int[] keys = new int[count];
            int[] values = new int[count];
            bool[] used = new bool[count];
            for (int i = 0; i < count; i++)
            {
                object entry = entries.GetValue(i);
                keys[i] = Convert.ToInt32(keyField.GetValue(entry));
                values[i] = (int)valueField.GetValue(entry);
                used[i] = !free.Contains(i);
            }

            StatusDict dict = StatusDict.FromLayout(keys, values, used, free.ToArray());

            // Make sure the layout reads back as what the Dictionary itself enumerates
            int index = 0;
            foreach (KeyValuePair<TKey, int> pair in source)
            {
                if (index >= dict.Count || dict.KeyAt(index) != Convert.ToInt32(pair.Key) || dict.ValueAt(index) != pair.Value) { return null; }
                index++;
            }
            return index == dict.Count ? dict : null;
        }
        #endregion

        #region Compare
        // What differs between a prediction and the real game, one line per difference
        public static List<string> Diff(BotGameState predicted, BotGameState actual)
        {
            List<string> diffs = new List<string>();
            BotBoard board = actual.Board;

            if (predicted.Winner != actual.Winner) { diffs.Add($"winner {predicted.Winner} vs {actual.Winner}"); }
            if (actual.Winner == 0)
            {
                if (predicted.Turn != actual.Turn) { diffs.Add($"turn {predicted.Turn} vs {actual.Turn}"); }
                if (predicted.MovementTurns != actual.MovementTurns) { diffs.Add($"movementTurns {predicted.MovementTurns} vs {actual.MovementTurns}"); }
                if (predicted.CanAttack != actual.CanAttack) { diffs.Add($"canAttack {predicted.CanAttack} vs {actual.CanAttack}"); }
                if (predicted.ExternalUsed != actual.ExternalUsed) { diffs.Add($"externalUsed {predicted.ExternalUsed} vs {actual.ExternalUsed}"); }
            }
            for (int p = 1; p <= 2; p++)
            {
                string a = predicted.PlayerMoveEffects[p].ToString(), b = actual.PlayerMoveEffects[p].ToString();
                if (a != b) { diffs.Add($"P{p} moveEffects [{a}] vs [{b}]"); }
            }

            string pendingPredicted = PendingNames(predicted), pendingActual = PendingNames(actual);
            if (pendingPredicted != pendingActual) { diffs.Add($"pending defeated [{pendingPredicted}] vs [{pendingActual}]"); }

            foreach (BotFigure real in actual.Figures)
            {
                BotFigure guess = predicted.FindFigure(real.ObjectName);
                if (guess == null) { diffs.Add($"{real.ObjectName}: missing from prediction"); continue; }
                string who = real.ObjectName;
                if (guess.Tile != real.Tile) { diffs.Add($"{who}: tile {board.Describe(guess.Tile)} vs {board.Describe(real.Tile)}"); }
                if (guess.Hp != real.Hp) { diffs.Add($"{who}: hp {guess.Hp} vs {real.Hp}"); }
                if (guess.Defeated != real.Defeated) { diffs.Add($"{who}: defeated {guess.Defeated} vs {real.Defeated}"); }
                string buffsA = Effects(guess.Buffs), buffsB = Effects(real.Buffs);
                if (buffsA != buffsB) { diffs.Add($"{who}: buffs [{buffsA}] vs [{buffsB}]"); }
                string debuffsA = Effects(guess.Debuffs), debuffsB = Effects(real.Debuffs);
                if (debuffsA != debuffsB) { diffs.Add($"{who}: debuffs [{debuffsA}] vs [{debuffsB}]"); }
                if (guess.FreshEffects != real.FreshEffects)
                {
                    diffs.Add($"{who}: effects gained this turn {guess.FreshEffects} vs {real.FreshEffects}");
                }
                for (int slot = 0; slot < 3; slot++)
                {
                    if (guess.GetCooldown(slot) != real.GetCooldown(slot))
                    {
                        diffs.Add($"{who}: {real.Moves[slot]?.Name} cooldown {guess.GetCooldown(slot)} vs {real.GetCooldown(slot)}");
                    }
                }
                string incomingA = guess.Incoming.ToString(), incomingB = real.Incoming.ToString();
                if (incomingA != incomingB) { diffs.Add($"{who}: incoming {incomingA} vs {incomingB}"); }
            }
            foreach (BotFigure guess in predicted.Figures)
            {
                if (!guess.Removed && actual.FindFigure(guess.ObjectName) == null) { diffs.Add($"{guess.ObjectName}: predicted but not in the game"); }
            }
            return diffs;
        }

        private static string PendingNames(BotGameState state)
        {
            List<string> names = new List<string>();
            foreach (int index in state.PendingDefeated)
            {
                BotFigure figure = state.Figures[index];
                if (!figure.Removed && !names.Contains(figure.ObjectName)) { names.Add(figure.ObjectName); }
            }
            names.Sort(string.CompareOrdinal);
            return string.Join(", ", names);
        }

        // Effect names in their stored order, since the order decides which effects tick
        public static string Effects(StatusDict dict)
        {
            List<string> parts = new List<string>();
            for (int i = 0; i < dict.Count; i++)
            {
                parts.Add(((FigurineEffect.StatusEffects)dict.KeyAt(i)) + ":" + dict.ValueAt(i));
            }
            return string.Join(" ", parts);
        }
        #endregion
    }
}
