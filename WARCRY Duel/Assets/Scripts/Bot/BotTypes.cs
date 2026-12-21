using System.Collections.Generic;

namespace WarcryBot
{
    // Every move the rules know, named like the move's coroutine (its name without spaces)
    public enum MoveId
    {
        Unknown, EmptyMove, Slash, Block, EmpoweredStrike, ShurikenThrow, Smokebomb, EnduringDefense,
        ImperviousBastion, RockSwing, Earthquake, ArcaneBlast, DeceptiveEnergy, ToxicBud, Ignite,
        GrowingFlames, Fortification, FruitfulFury, CleansingRose, Rejuvinate, HeatSiphon
    }

    // A move asset's data. Shared and never changed, so copies of a game can point at the same one.
    public sealed class BotMove
    {
        public readonly string Name;
        public readonly MoveId Id;
        public readonly FigurineMove.moveTypes Type;
        public readonly int Cooldown;

        public BotMove(string name, FigurineMove.moveTypes type, int cooldown)
        {
            Name = name;
            Type = type;
            Cooldown = cooldown;
            Id = System.Enum.TryParse(name.Replace(" ", ""), out MoveId id) ? id : MoveId.Unknown;
        }

        // A move with no coroutine in MoveManager (the Empty Move) does nothing at all
        public bool HasCoroutine { get { return Id != MoveId.Unknown && Id != MoveId.EmptyMove; } }
    }

    // A small ordered list of (key, stacks), like the Dictionaries in FigurineEffect: Add fails on a
    // key that's already there, where the game's Dictionary.Add throws.
    public sealed class EffectList
    {
        private readonly List<int> keys = new List<int>(2);
        private readonly List<int> values = new List<int>(2);

        public int Count { get { return keys.Count; } }
        public int KeyAt(int i) { return keys[i]; }
        public int ValueAt(int i) { return values[i]; }

        public bool Add(int key, int value)
        {
            if (keys.Contains(key)) { return false; }
            keys.Add(key);
            values.Add(value);
            return true;
        }

        public void Clear() { keys.Clear(); values.Clear(); }

        public EffectList Clone()
        {
            EffectList copy = new EffectList();
            copy.keys.AddRange(keys);
            copy.values.AddRange(values);
            return copy;
        }

        public override string ToString()
        {
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            for (int i = 0; i < keys.Count; i++)
            {
                if (i > 0) { text.Append(' '); }
                text.Append(keys[i]).Append(':').Append(values[i]);
            }
            return text.ToString();
        }
    }

    // A figure's FigurineEffect: what it will take the next time TakeEffect runs on it
    public sealed class BotIncoming
    {
        public int Damage;
        public bool Block;
        public EffectList SelfBuffs = new EffectList();
        public EffectList SelfDebuffs = new EffectList();
        public EffectList SelfBuffsRemove = new EffectList();
        public EffectList SelfDebuffsRemove = new EffectList();
        public EffectList EnemyBuffs = new EffectList();
        public EffectList EnemyDebuffs = new EffectList();
        public EffectList MoveEffects = new EffectList();

        public bool IsEmpty
        {
            get
            {
                return Damage == 0 && !Block && SelfBuffs.Count == 0 && SelfDebuffs.Count == 0 &&
                       SelfBuffsRemove.Count == 0 && SelfDebuffsRemove.Count == 0 && EnemyBuffs.Count == 0 &&
                       EnemyDebuffs.Count == 0 && MoveEffects.Count == 0;
            }
        }

        public BotIncoming Clone()
        {
            if (IsEmpty) { return new BotIncoming(); }
            return new BotIncoming
            {
                Damage = Damage,
                Block = Block,
                SelfBuffs = SelfBuffs.Clone(),
                SelfDebuffs = SelfDebuffs.Clone(),
                SelfBuffsRemove = SelfBuffsRemove.Clone(),
                SelfDebuffsRemove = SelfDebuffsRemove.Clone(),
                EnemyBuffs = EnemyBuffs.Clone(),
                EnemyDebuffs = EnemyDebuffs.Clone(),
                MoveEffects = MoveEffects.Clone()
            };
        }

        public override string ToString()
        {
            if (IsEmpty) { return "-"; }
            return $"dmg={Damage} block={Block} selfBuffs[{SelfBuffs}] selfDebuffs[{SelfDebuffs}] " +
                   $"removeBuffs[{SelfBuffsRemove}] removeDebuffs[{SelfDebuffsRemove}] enemyBuffs[{EnemyBuffs}] " +
                   $"enemyDebuffs[{EnemyDebuffs}] moveEffects[{MoveEffects}]";
        }
    }

    public sealed class BotFigure
    {
        public int Index;               // position in BotGameState.Figures
        public string ObjectName;       // the GameObject's name, which is unique
        public string Kind;             // figurineName
        public int Owner;               // 1 or 2
        public int Tile;                // index into BotBoard, -1 once removed
        public bool Removed;            // a despawned rock

        public int Hp, MaxHp, Atk, Def, Mp;
        public bool Spawnable, AbleToFight, Defeated, LifestealAbility;
        public bool TeamUnit;           // in its player's PlayerTeamUnits, so its cooldowns tick
        public int WaitGainedTurn;      // Figurine.waitGainedTurn

        public BotMove[] Moves;         // move1..move3
        public int[] CooldownKey;       // moveCooldowns is keyed by move asset: slots holding the same move share one entry
        public int[] Cooldowns;         // indexed by CooldownKey

        public StatusDict Buffs = new StatusDict();
        public StatusDict Debuffs = new StatusDict();
        public BotIncoming Incoming = new BotIncoming();

        public int GetCooldown(int slot) { return Cooldowns[CooldownKey[slot]]; }
        public void SetCooldown(int slot, int value) { Cooldowns[CooldownKey[slot]] = value; }

        public bool HasBuff(FigurineEffect.StatusEffects effect) { return Buffs.ContainsKey((int)effect); }
        public bool HasDebuff(FigurineEffect.StatusEffects effect) { return Debuffs.ContainsKey((int)effect); }

        public BotFigure Clone()
        {
            BotFigure copy = (BotFigure)MemberwiseClone();
            copy.Cooldowns = (int[])Cooldowns.Clone();
            copy.Buffs = Buffs.Clone();
            copy.Debuffs = Debuffs.Clone();
            copy.Incoming = Incoming.Clone();
            return copy;
        }

        public override string ToString() { return ObjectName; }
    }
}
