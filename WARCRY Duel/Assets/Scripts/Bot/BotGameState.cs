using System;
using System.Collections.Generic;
using SE = FigurineEffect.StatusEffects;
using ME = FigurineEffect.MoveEffects;

namespace WarcryBot
{
    // Picks where a Pushback sends the figure: returns one of options (tile indices)
    public delegate int PushChooser(BotGameState state, BotFigure pushed, List<int> options, int chooserPlayer);

    // The bot's own copy of the game: plain C#, no animations, no networking, no events, and
    // cheap to copy, so a search can try a turn and throw the result away. Every rule here
    // mirrors the real code (named in the comments), quirks included, so its predictions match
    // what the real game does. BotModelCheck compares the two while a match plays.
    public sealed class BotGameState
    {
        public BotBoard Board;
        public List<BotFigure> Figures = new List<BotFigure>();
        public BotFigure RockTemplate;          // Rock_Spawnable's stats, for Fortification

        public int Turn;                        // whose turn: 1 or 2
        public int TurnNumber;                  // Multiplayer_GameManager.currentTurn
        public int MovementTurns;
        public bool CanAttack;
        public bool ExternalUsed;
        public int Winner;                      // 0 while the game goes on

        // SectionManager.defeatedFigurines: knocked out, but not sent to the infirmary yet
        public List<int> PendingDefeated = new List<int>();
        public int[] KnockedOut = new int[3];       // [player] -> their units knocked out since the state was captured (the scoring counts them)

        // Multiplayer_Player.moveEffects, [1] and [2]: queued Pushback / Growing Flames
        public StatusDict[] PlayerMoveEffects = { null, new StatusDict(), new StatusDict() };

        public bool IsOver { get { return Winner != 0; } }


        public static int Other(int player) { return player == 1 ? 2 : 1; }

        public BotGameState Clone()
        {
            BotGameState copy = (BotGameState)MemberwiseClone();
            copy.Figures = new List<BotFigure>(Figures.Count);
            foreach (BotFigure figure in Figures) { copy.Figures.Add(figure.Clone()); }
            copy.PendingDefeated = new List<int>(PendingDefeated);
            copy.KnockedOut = (int[])KnockedOut.Clone();
            copy.PlayerMoveEffects = new StatusDict[] { null, PlayerMoveEffects[1].Clone(), PlayerMoveEffects[2].Clone() };
            return copy;
        }

        #region Queries
        public bool IsOccupied(int tile)
        {
            foreach (BotFigure figure in Figures)
            {
                if (!figure.Removed && figure.Tile == tile) { return true; }
            }
            return false;
        }

        // Figurine.GetPossiblePositions: the tiles reachable at each step, or null
        public List<int>[] PossiblePositionLevels(BotFigure figure)
        {
            if (figure.Removed) { return null; }
            return GameRules.ReachableTiles(figure.Tile, figure.Mp, tile => Board.Adjacent[tile], IsOccupied);
        }

        // Every tile the figure could move to, once each
        public List<int> PossiblePositions(BotFigure figure)
        {
            List<int> result = new List<int>();
            List<int>[] levels = PossiblePositionLevels(figure);
            if (levels == null) { return result; }
            foreach (List<int> level in levels)
            {
                foreach (int tile in level)
                {
                    if (!result.Contains(tile)) { result.Add(tile); }
                }
            }
            return result;
        }

        // Figurine.GetPossibleTargets: enemies on the figure's neighbouring tiles
        public List<BotFigure> Targets(BotFigure figure)
        {
            List<BotFigure> targets = new List<BotFigure>();
            if (figure.Removed) { return targets; }
            foreach (int tile in Board.Adjacent[figure.Tile])
            {
                foreach (BotFigure other in Figures)
                {
                    if (other.Removed || other.Owner == figure.Owner || other.Defeated) { continue; }
                    if (other.Tile == tile) { targets.Add(other); }
                }
            }
            return targets;
        }

        // The moves BattleUI accepts in a fight: off cooldown, not Passive or External
        public List<int> UsableFightMoves(BotFigure figure)
        {
            List<int> slots = new List<int>(3);
            for (int slot = 0; slot < 3; slot++)
            {
                BotMove move = figure.Moves[slot];
                if (move == null) { continue; }
                if (GameRules.CanUseInFight(move.Type, move.Name, figure.GetCooldown(slot), figure.Buffs.Get((int)SE.Lifesteal))) { slots.Add(slot); }
            }
            return slots;
        }

        public BotFigure FindFigure(string objectName)
        {
            foreach (BotFigure figure in Figures)
            {
                if (!figure.Removed && figure.ObjectName == objectName) { return figure; }
            }
            return null;
        }
        #endregion

        #region Movement
        // DetectSelectFigure / DetectMoveFigure / BotMoveFigure
        public bool CanMove(BotFigure figure, int tile)
        {
            if (IsOver || figure.Removed || figure.Owner != Turn || MovementTurns < 1) { return false; }
            if (Board.NameHasInfirmary[figure.Tile] || IsWaiting(figure)) { return false; }
            return PossiblePositions(figure).Contains(tile);
        }

        public static bool IsWaiting(BotFigure figure)
        {
            return figure.HasDebuff(SE.Wait) && GameRules.WaitBlocksMovement(figure.Debuffs.Get((int)SE.Wait));
        }

        public bool Move(BotFigure figure, int tile)
        {
            if (!CanMove(figure, tile)) { return false; }
            MovementTurns--;
            MovementSequence(figure, tile);
            return true;
        }

        // Figurine.MovementSequence: land, check for a surround kill, then OnStopMoving
        private void MovementSequence(BotFigure figure, int tile)
        {
            figure.Tile = tile;
            CheckForSurroundKill(figure);
            CheckForWin(figure);
            SendUnitsToInfirmary();
        }

        // Figurine.CheckForSurroundKill: an enemy next to the figure whose every neighbour
        // holds one of the figure's team is knocked out
        private void CheckForSurroundKill(BotFigure figure)
        {
            foreach (BotFigure enemy in Targets(figure))
            {
                if (Targets(enemy).Count == Board.Adjacent[enemy.Tile].Length) { Defeated(enemy); }
            }
        }

        // Multiplayer_GameManager.CheckForWin
        private void CheckForWin(BotFigure figure)
        {
            if (figure.Tile == Board.Player1Goal && figure.Owner == 2) { Winner = 2; }
            else if (figure.Tile == Board.Player2Goal && figure.Owner == 1) { Winner = 1; }
        }
        #endregion

        #region Defeat and the infirmary
        // Figurine.Defeated
        private void Defeated(BotFigure figure)
        {
            figure.Defeated = true;
            figure.Buffs.Clear();
            figure.Debuffs.Clear();
            PendingDefeated.Add(figure.Index);
        }

        // SectionManager.SendUnitsToInfirmary, one figure after another
        private void SendUnitsToInfirmary()
        {
            if (PendingDefeated.Count == 0) { return; }
            List<int> pending = new List<int>(PendingDefeated);
            PendingDefeated.Clear();

            List<int> done = new List<int>();
            foreach (int index in pending)
            {
                BotFigure figure = Figures[index];
                if (figure.Removed || done.Contains(index)) { continue; }
                done.Add(index);

                if (figure.Spawnable)
                {
                    figure.Removed = true;
                    figure.Tile = -1;
                    continue;
                }
                SendToInfirmary(figure);
            }
        }

        // SectionManager.SendToInfirmary: refill HP, shuffle the bench down toward the first free
        // slot, and put the figure in the last slot. The unit leaving "Infirmary" gets Wait.
        private void SendToInfirmary(BotFigure figure)
        {
            KnockedOut[figure.Owner]++;
            figure.Hp = figure.MaxHp;
            figure.Defeated = false;
            figure.Buffs.Clear();       // UpdateFigureHPClientRpc, which also runs on the host
            figure.Debuffs.Clear();

            int[] bench = Board.Bench[figure.Owner];
            int benchCount = bench.Length;
            int emptySlot = GameRules.InfirmaryShuffleStart(benchCount, slot => UnitAt(bench[slot], figure) != null);
            if (emptySlot < 0) { return; }

            List<BotFigure> units = new List<BotFigure>();
            for (int slot = emptySlot + 1; slot < benchCount; slot++) { units.Add(UnitAt(bench[slot], figure)); }
            for (int i = 0; i < units.Count; i++)
            {
                BotFigure unit = units[i];
                if (unit == null) { continue; }
                int slot = emptySlot + 1 + i;
                if (Board.Names[bench[slot]] == "Infirmary")
                {
                    unit.Debuffs.Remove((int)SE.Wait);
                    Gain(unit, unit.Debuffs, (int)SE.Wait, GameRules.WaitStacksOnLeavingInfirmary);
                }
                unit.Tile = bench[slot - 1];
            }
            figure.Tile = bench[benchCount - 1];
        }

        private BotFigure UnitAt(int tile, BotFigure except)
        {
            foreach (BotFigure other in Figures)
            {
                if (other != except && !other.Removed && other.Owner == except.Owner && other.Tile == tile) { return other; }
            }
            return null;
        }
        #endregion

        #region Taking effects
        private static bool IsPersistent(int effect) { return effect == (int)SE.Lifesteal; }

        // Figurine.GainEffect
        private void Gain(BotFigure figure, StatusDict effects, int effect, int stacks)
        {
            if (!effects.ContainsKey(effect) && GameRules.GainedOnOwnTurn(figure.Owner, Turn)) { figure.FreshEffects |= 1 << effect; }
            effects.AddOrIncrease(effect, stacks);
        }

        // Figurine.TakeEffect
        private void TakeEffect(BotFigure figure)
        {
            BotIncoming incoming = figure.Incoming;

            if (figure.HasBuff(SE.Stealth) && figure.Buffs.Get((int)SE.Stealth) >= 1) { incoming.Block = true; }

            if (figure.BlockAllHits) { incoming.Block = true; }

            int defense = GameRules.Defense(figure.Def, figure.HasBuff(SE.DefenseUp), figure.HasDebuff(SE.DefenseDown));

            if (incoming.Block)
            {
                incoming.Damage = 0;
                incoming.EnemyDebuffs.Clear();
            }
            if (incoming.Damage < 0) { incoming.Damage = 0; }

            figure.Hp -= GameRules.FinalDamage(incoming.Damage, defense);

            // A figure that can't receive effects (the rock) keeps its statuses as they are
            if (figure.CanReceiveEffects)
            {
                if (incoming.RemoveAllDebuffs) { figure.Debuffs.Clear(); }
                for (int i = 0; i < incoming.SelfBuffs.Count; i++) { Gain(figure, figure.Buffs, incoming.SelfBuffs.KeyAt(i), incoming.SelfBuffs.ValueAt(i)); }
                for (int i = 0; i < incoming.SelfDebuffs.Count; i++) { Gain(figure, figure.Debuffs, incoming.SelfDebuffs.KeyAt(i), incoming.SelfDebuffs.ValueAt(i)); }
                for (int i = 0; i < incoming.SelfBuffsRemove.Count; i++) { figure.Buffs.Remove(incoming.SelfBuffsRemove.KeyAt(i)); }
                for (int i = 0; i < incoming.SelfDebuffsRemove.Count; i++) { figure.Debuffs.Remove(incoming.SelfDebuffsRemove.KeyAt(i)); }
                for (int i = 0; i < incoming.EnemyBuffs.Count; i++) { Gain(figure, figure.Buffs, incoming.EnemyBuffs.KeyAt(i), incoming.EnemyBuffs.ValueAt(i)); }
                for (int i = 0; i < incoming.EnemyDebuffs.Count; i++) { Gain(figure, figure.Debuffs, incoming.EnemyDebuffs.KeyAt(i), incoming.EnemyDebuffs.ValueAt(i)); }
            }

            // Multiplayer_Player.ApplyMoveEffect queues it on the figure's player. A second copy of
            // the same effect throws there, which also ends TakeEffect before the defeat check.
            for (int i = 0; i < incoming.MoveEffects.Count; i++)
            {
                if (!PlayerMoveEffects[figure.Owner].Add(incoming.MoveEffects.KeyAt(i), incoming.MoveEffects.ValueAt(i))) { return; }
            }

            if (figure.Hp <= 0)
            {
                figure.Hp = 0;
                Defeated(figure);
            }
            figure.Incoming = new BotIncoming();
        }
        #endregion

        #region Fights
        // DetectAttackFigure's checks: never from the bench or the infirmary, never by a figure that can't fight
        public bool CanAttackWith(BotFigure attacker, BotFigure target)
        {
            if (IsOver || attacker.Removed || target.Removed || attacker.Owner != Turn || !CanAttack || !attacker.AbleToFight) { return false; }
            if (target.Owner == attacker.Owner || Board.ParentHasBench[attacker.Tile]) { return false; }
            return Targets(attacker).Contains(target);
        }

        // A whole fight, from both moves to the end of the turn. The real game reaches the same
        // place through MoveManager, EndCombatCoroutine, InitiatingMoveEffects and ChangeTurn.
        public bool Fight(BotFigure attacker, BotFigure defender, int attackerSlot, int defenderSlot, PushChooser chooser)
        {
            if (!CanAttackWith(attacker, defender)) { return false; }
            if (!UsableFightMoves(attacker).Contains(attackerSlot) || !UsableFightMoves(defender).Contains(defenderSlot)) { return false; }

            ResolveClash(attacker, defender, attackerSlot, defenderSlot);

            // Where each stood before a knockout moves it (Growing Flames splashes from there)
            int attackerTile = attacker.Tile, defenderTile = defender.Tile;
            SendUnitsToInfirmary();                     // EndCombatEvent
            ResolveMoveEffects(attacker, defender, attackerTile, defenderTile, chooser);
            if (!IsOver) { ChangeTurn(false); }
            return true;
        }

        private sealed class MoveRun
        {
            public BotFigure User, Target;
            public BotMove Move;
            public int Slot, Attack;
            public bool Aborted;            // the game's move coroutine threw
            public int ShurikenHits;
        }

        // Both moves run in the same frame, player 1's first. Each writes into the incoming
        // effects at once, then TakeEffect lands on its target 0.1s later; Shuriken Throw's three
        // hits land at 0.25s, 0.5s and 0.75s, each queued right after the last one lands.
        private void ResolveClash(BotFigure attacker, BotFigure defender, int attackerSlot, int defenderSlot)
        {
            MoveRun attackerRun = NewRun(attacker, defender, attackerSlot);
            MoveRun defenderRun = NewRun(defender, attacker, defenderSlot);
            MoveRun[] runs = attacker.Owner == 1 ? new[] { attackerRun, defenderRun } : new[] { defenderRun, attackerRun };

            foreach (MoveRun run in runs) { StartMove(run); }

            // Times in units of 0.05s
            for (int time = 1; time <= 15; time++)
            {
                foreach (MoveRun run in runs)
                {
                    if (run.Aborted || !run.Move.HasCoroutine) { continue; }
                    if (run.Move.Id == MoveId.ShurikenThrow)
                    {
                        if (time % 5 != 0) { continue; }
                        TakeEffect(run.Target);
                        if (time < 15 && !AddShurikenHit(run)) { run.Aborted = true; }
                    }
                    else if (time == 2)
                    {
                        TakeEffect(run.Target);
                    }
                }
            }

            attacker.BlockAllHits = defender.BlockAllHits = false;

            // MoveManager.UseMoveCoroutine resets each move's cooldown once it's done
            attacker.SetCooldown(attackerSlot, attacker.Moves[attackerSlot].Cooldown);
            defender.SetCooldown(defenderSlot, defender.Moves[defenderSlot].Cooldown);
        }

        private static MoveRun NewRun(BotFigure user, BotFigure target, int slot)
        {
            int attack = GameRules.AttackWithBuffs(user.Atk, user.HasBuff(SE.AttackUp));
            return new MoveRun { User = user, Target = target, Move = user.Moves[slot], Slot = slot, Attack = attack };
        }

        // The part of each MoveManager move that runs before its first wait
        private void StartMove(MoveRun run)
        {
            BotIncoming self = run.User.Incoming;
            BotIncoming enemy = run.Target.Incoming;
            int attack = run.Attack;
            bool ok = true;

            switch (run.Move.Id)
            {
                case MoveId.Slash:
                case MoveId.RockSwing:
                    enemy.Damage += (int)(attack * 1.0);
                    break;
                case MoveId.Block:
                    self.Block = true;
                    break;
                case MoveId.ImperviousBastion:
                    run.User.BlockAllHits = true;
                    self.RemoveAllDebuffs = true;
                    break;
                case MoveId.EmpoweredStrike:
                    enemy.Damage += (int)(attack * 2.0);
                    break;
                case MoveId.ShurikenThrow:
                    ok = AddShurikenHit(run);
                    break;
                case MoveId.Smokebomb:
                    ok = self.SelfBuffs.Add((int)SE.Stealth, 1);
                    if (ok) { self.Block = true; }
                    break;
                case MoveId.EnduringDefense:
                    ok = self.SelfBuffs.Add((int)SE.DefenseUp, 3);
                    break;
                case MoveId.Earthquake:
                    enemy.Damage += (int)(attack * 1.5);
                    ok = enemy.MoveEffects.Add((int)ME.Pushback, 1);
                    break;
                case MoveId.ArcaneBlast:
                    enemy.Damage += (int)(attack * 1.0);
                    if (run.User.LifestealAbility) { ok = self.SelfBuffs.Add((int)SE.Lifesteal, 1); }
                    break;
                case MoveId.DeceptiveEnergy:
                    int stacks = run.User.Buffs.Get((int)SE.Lifesteal);
                    enemy.Damage += ((int)(attack * 1.0)) * stacks;
                    ok = self.SelfBuffsRemove.Add((int)SE.Lifesteal, stacks);
                    break;
                case MoveId.ToxicBud:
                    enemy.Damage += (int)(attack * 1.0);
                    ok = enemy.EnemyDebuffs.Add((int)SE.DefenseDown, 1);
                    break;
                case MoveId.Ignite:
                    enemy.Damage += (int)(attack * 1.0);
                    ok = enemy.EnemyDebuffs.Add((int)SE.Burn, 2);
                    break;
                case MoveId.GrowingFlames:
                    enemy.Damage += (int)(attack * 1.0);
                    ok = enemy.EnemyDebuffs.Add((int)SE.Burn, 2) && enemy.MoveEffects.Add((int)ME.GrowingFlames, 1);
                    break;
                default:
                    break;
            }
            if (!ok) { run.Aborted = true; }
        }

        private static bool AddShurikenHit(MoveRun run)
        {
            run.Target.Incoming.Damage += (int)(run.Attack * 0.5);
            run.ShurikenHits++;
            return run.Target.Incoming.EnemyDebuffs.Add((int)SE.Bleed, 1);
        }

        // Multiplayer_GameManager.InitiatingMoveEffects: the attacker's queue first, then the
        // defender's, each effect removed from its own queue once handled
        private void ResolveMoveEffects(BotFigure attacker, BotFigure defender, int attackerTile, int defenderTile, PushChooser chooser)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                int player = pass == 0 ? attacker.Owner : defender.Owner;
                BotFigure battleFigure = pass == 0 ? attacker : defender;
                BotFigure user = pass == 0 ? defender : attacker;
                StatusDict queue = PlayerMoveEffects[player];

                List<int> effects = new List<int>();
                for (int k = 0; k < queue.Count; k++) { effects.Add(queue.KeyAt(k)); }

                foreach (int effect in effects)
                {
                    if (effect == (int)ME.Pushback)
                    {
                        // Nothing to push once the figure is knocked out: in the infirmary, or a
                        // rock that was despawned
                        List<int>[] levels = battleFigure.Removed || Board.ParentHasBench[battleFigure.Tile] ? null : PossiblePositionLevels(battleFigure);
                        if (levels != null)
                        {
                            List<int> options = new List<int>();
                            foreach (int tile in levels[0]) { if (!options.Contains(tile)) { options.Add(tile); } }
                            int choice = chooser != null ? chooser(this, battleFigure, options, Other(player)) : options[0];
                            if (!options.Contains(choice)) { choice = options[0]; }
                            MovementSequence(battleFigure, choice);
                        }
                    }
                    else if (effect == (int)ME.GrowingFlames)
                    {
                        GrowingFlamesSplash(pass == 0 ? attackerTile : defenderTile, user);
                    }
                    queue.Remove(effect);
                }
            }
        }

        // Multiplayer_GameManager.GrowingFlamesMoveEffect: hits the burned figure's teammates
        // next to the tile it stood on at the end of the fight, even if the hit knocked it out
        private void GrowingFlamesSplash(int centerTile, BotFigure user)
        {
            if (centerTile < 0) { return; }

            List<BotFigure> hit = new List<BotFigure>();
            foreach (int tile in Board.Adjacent[centerTile])
            {
                foreach (BotFigure figure in Figures)
                {
                    if (figure.Removed || figure == user || figure.Owner == user.Owner || figure.Defeated) { continue; }
                    if (figure.Tile == tile) { hit.Add(figure); }
                }
            }

            foreach (BotFigure figure in hit)
            {
                figure.Incoming.Damage += GameRules.GrowingFlamesSplashDamage(user.Atk);
                if (!figure.Incoming.EnemyDebuffs.Add((int)SE.Burn, 2)) { return; }
                TakeEffect(figure);
            }
            SendUnitsToInfirmary();     // SplashDamageEvent
        }
        #endregion

        #region Turns
        // The End Turn button (PlayerUI.OnEndTurn): ChangeTurn, then the infirmary flush
        public void EndTurn()
        {
            if (IsOver) { return; }
            ChangeTurn(true);
        }

        // Multiplayer_GameManager.ChangeTurn, plus what OnChangeTurn starts: the new player's
        // cooldowns go down, then the status effects of the player whose turn ended tick
        private void ChangeTurn(bool fromEndTurnButton)
        {
            Turn = Other(Turn);
            MovementTurns = 1;
            CanAttack = true;
            ExternalUsed = false;
            TurnNumber++;

            foreach (BotFigure figure in Figures)
            {
                if (figure.Removed || !figure.TeamUnit || figure.Owner != Turn) { continue; }
                for (int slot = 0; slot < 3; slot++)
                {
                    int key = figure.CooldownKey[slot];
                    figure.Cooldowns[key]--;
                    if (figure.Cooldowns[key] <= 0) { figure.Cooldowns[key] = 0; }
                }
            }

            List<BotFigure> ticked = new List<BotFigure>();
            foreach (BotFigure figure in Figures)
            {
                if (figure.Removed || figure.Owner == Turn) { continue; }     // the player whose turn just ended
                if (TickStatusEffects(figure)) { ticked.Add(figure); }
            }

            if (fromEndTurnButton) { SendUnitsToInfirmary(); }

            // Half a second later each tick checks for a knockout (OnDefeatedByStatusEffect)
            foreach (BotFigure figure in ticked)
            {
                if (figure.Hp <= 0 && !figure.Removed)
                {
                    figure.Hp = 0;
                    Defeated(figure);
                    SendUnitsToInfirmary();
                }
            }
        }

        // Figurine.InflictStatusEffectServerRpc: every buff, then every debuff, loses a stack.
        // Returns whether any tick will check for a knockout.
        private bool TickStatusEffects(BotFigure figure)
        {
            bool checks = false;
            foreach (int effect in Keys(figure.Buffs))
            {
                if (IsPersistent(effect) || (figure.FreshEffects & (1 << effect)) != 0) { continue; }
                int stacks = figure.Buffs.Get(effect) - 1;
                if (stacks == 0) { figure.Buffs.Remove(effect); } else { figure.Buffs.Set(effect, stacks); }
                checks = true;
            }

            foreach (int effect in Keys(figure.Debuffs))
            {
                if ((figure.FreshEffects & (1 << effect)) != 0) { continue; }
                switch ((SE)effect)
                {
                    case SE.Bleed:
                        figure.Hp -= GameRules.BleedDamage(figure.MaxHp);
                        break;
                    case SE.Burn:
                        figure.Hp -= GameRules.BurnDamage;
                        break;
                    case SE.Decay:
                        if (GameRules.DecayKnocksOut(figure.Debuffs.Get(effect))) { figure.Hp = 0; }
                        break;
                }
                if (IsPersistent(effect)) { continue; }
                int stacks = figure.Debuffs.Get(effect) - 1;
                if (stacks == 0) { figure.Debuffs.Remove(effect); } else { figure.Debuffs.Set(effect, stacks); }
                checks = true;
            }
            figure.FreshEffects = 0;
            return checks;
        }

        private static List<int> Keys(StatusDict dict)
        {
            List<int> keys = new List<int>(dict.Count);
            for (int i = 0; i < dict.Count; i++) { keys.Add(dict.KeyAt(i)); }
            return keys;
        }
        #endregion

        #region External Moves
        // MoveManager.CanUseExternalMove
        public bool CanUseExternal(BotFigure figure, int slot)
        {
            if (IsOver || figure.Removed || figure.Owner != Turn || ExternalUsed) { return false; }
            if (Board.ParentHasBench[figure.Tile]) { return false; }
            BotMove move = figure.Moves[slot];
            if (move == null || move.Type != FigurineMove.moveTypes.External || figure.GetCooldown(slot) != 0) { return false; }
            // The game checks the first slot holding a move with this name
            for (int s = 0; s < slot; s++)
            {
                if (figure.Moves[s] != null && figure.Moves[s].Name == move.Name) { return false; }
            }
            return true;
        }

        // Multiplayer_Player.CompleteExternalMove. target is the tapped figure (Fruitful Fury,
        // Cleansing Rose, Rejuvinate), targetTile the tapped tile (Fortification), and
        // debuffChoice which debuff Cleansing Rose removes (the game rolls it at random).
        // Returns false when the game would cancel the move.
        public bool UseExternal(BotFigure figure, int slot, BotFigure target, int targetTile, int debuffChoice)
        {
            if (!CanUseExternal(figure, slot)) { return false; }

            bool success;
            switch (figure.Moves[slot].Id)
            {
                case MoveId.Fortification: success = Fortification(figure, targetTile); break;
                case MoveId.FruitfulFury: success = FruitfulFury(figure, target); break;
                case MoveId.CleansingRose: success = CleansingRose(figure, target, debuffChoice); break;
                case MoveId.Rejuvinate: success = Rejuvinate(figure, target); break;
                case MoveId.HeatSiphon: success = HeatSiphon(figure); break;
                default: success = false; break;
            }
            if (!success) { return false; }

            figure.SetCooldown(slot, figure.Moves[slot].Cooldown);
            ExternalUsed = true;
            SendUnitsToInfirmary();     // OnCompletedExternalMove
            return true;
        }

        // Which tiles or figures each External Move accepts, for building the list of actions
        public List<int> FortificationTiles(BotFigure figure)
        {
            List<int>[] levels = PossiblePositionLevels(figure);
            return levels == null ? new List<int>() : new List<int>(levels[0]);
        }

        private bool IsOwnAndNotInInfirmary(BotFigure figure, BotFigure target)
        {
            return target != null && !target.Removed && target.Owner == figure.Owner && !Board.NameHasInfirmary[target.Tile];
        }

        private bool IsNextTo(BotFigure figure, BotFigure target)
        {
            return Array.IndexOf(Board.Adjacent[figure.Tile], target.Tile) >= 0;
        }

        private bool Fortification(BotFigure figure, int tile)
        {
            if (tile < 0 || Board.ParentHasBench[tile] || !FortificationTiles(figure).Contains(tile)) { return false; }

            string rockName = $"Player {figure.Owner} - Rock_Spawnable(Clone)";
            BotFigure oldRock = FindFigure(rockName);
            if (oldRock != null)
            {
                oldRock.Removed = true;
                oldRock.Tile = -1;
            }

            BotFigure rock = RockTemplate.Clone();
            rock.Index = Figures.Count;
            rock.ObjectName = rockName;
            rock.Owner = figure.Owner;
            rock.Tile = tile;
            rock.Removed = false;
            rock.TeamUnit = false;
            rock.Debuffs = new StatusDict();
            rock.FreshEffects = 0;
            Gain(rock, rock.Debuffs, (int)SE.Decay, GameRules.RockDecayStacks);
            Figures.Add(rock);

            CheckForSurroundKill(rock);
            return true;
        }

        private bool FruitfulFury(BotFigure figure, BotFigure target)
        {
            if (!IsOwnAndNotInInfirmary(figure, target) || !target.CanReceiveEffects || !figure.HasBuff(SE.Lifesteal)) { return false; }

            target.Hp += figure.Buffs.Get((int)SE.Lifesteal) * figure.Atk;
            if (target.Hp > target.MaxHp) { target.Hp = target.MaxHp; }
            TakeEffect(target);
            figure.Buffs.Remove((int)SE.Lifesteal);
            return true;
        }

        private bool CleansingRose(BotFigure figure, BotFigure target, int debuffChoice)
        {
            if (!IsOwnAndNotInInfirmary(figure, target) || !target.CanReceiveEffects || !IsNextTo(figure, target) || target.Debuffs.Count == 0) { return false; }
            if (debuffChoice < 0 || debuffChoice >= target.Debuffs.Count) { debuffChoice = 0; }
            target.Debuffs.Remove(target.Debuffs.KeyAt(debuffChoice));
            return true;
        }

        private bool Rejuvinate(BotFigure figure, BotFigure target)
        {
            if (!IsOwnAndNotInInfirmary(figure, target) || !target.CanReceiveEffects || !IsNextTo(figure, target)) { return false; }
            Gain(target, target.Buffs, (int)SE.AttackUp, 2);
            TakeEffect(target);
            return true;
        }

        private bool HeatSiphon(BotFigure figure)
        {
            int removed = 0;
            foreach (BotFigure other in Figures)
            {
                if (other.Removed || !other.HasDebuff(SE.Burn)) { continue; }
                other.Debuffs.Remove((int)SE.Burn);
                removed++;
                figure.Hp += 3;
                if (figure.Hp > figure.MaxHp) { figure.Hp = figure.MaxHp; }
            }
            if (removed > 0 && !figure.Incoming.SelfBuffs.Add((int)SE.AttackUp, removed)) { return false; }
            TakeEffect(figure);
            return true;
        }
        #endregion
    }
}
