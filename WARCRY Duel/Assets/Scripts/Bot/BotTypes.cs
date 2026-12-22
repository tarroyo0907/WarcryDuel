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

        // A move with no coroutine in MoveManager does nothing at all. The Empty Move has one: it
        // queues nothing but still lands TakeEffect on the other figure, like every move
        public bool HasCoroutine { get { return Id != MoveId.Unknown; } }
    }

    // A small ordered list of (key, stacks), like the Dictionaries in FigurineEffect: Add fails on a
    // key that's already there, where the game's Dictionary.Add throws.
    // The lists are only made once something is added: most stay empty, and the search copies
    // the game thousands of times a turn.
    public sealed class EffectList
    {
        private List<int> keys;
        private List<int> values;

        public int Count { get { return keys == null ? 0 : keys.Count; } }
        public int KeyAt(int i) { return keys[i]; }
        public int ValueAt(int i) { return values[i]; }

        public bool Add(int key, int value)
        {
            if (keys == null)
            {
                keys = new List<int>(2);
                values = new List<int>(2);
            }
            if (keys.Contains(key)) { return false; }
            keys.Add(key);
            values.Add(value);
            return true;
        }

        public void Clear()
        {
            if (keys == null) { return; }
            keys.Clear();
            values.Clear();
        }

        public EffectList Clone()
        {
            EffectList copy = new EffectList();
            if (Count > 0)
            {
                copy.keys = new List<int>(keys);
                copy.values = new List<int>(values);
            }
            return copy;
        }

        public override string ToString()
        {
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            for (int i = 0; i < Count; i++)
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
        public bool RemoveAllDebuffs;
        // Each list is only made when first asked for: almost every figure has nothing incoming
        private EffectList selfBuffs, selfDebuffs, selfBuffsRemove, selfDebuffsRemove, enemyBuffs, enemyDebuffs, moveEffects;
        public EffectList SelfBuffs { get { return selfBuffs ?? (selfBuffs = new EffectList()); } set { selfBuffs = value; } }
        public EffectList SelfDebuffs { get { return selfDebuffs ?? (selfDebuffs = new EffectList()); } set { selfDebuffs = value; } }
        public EffectList SelfBuffsRemove { get { return selfBuffsRemove ?? (selfBuffsRemove = new EffectList()); } set { selfBuffsRemove = value; } }
        public EffectList SelfDebuffsRemove { get { return selfDebuffsRemove ?? (selfDebuffsRemove = new EffectList()); } set { selfDebuffsRemove = value; } }
        public EffectList EnemyBuffs { get { return enemyBuffs ?? (enemyBuffs = new EffectList()); } set { enemyBuffs = value; } }
        public EffectList EnemyDebuffs { get { return enemyDebuffs ?? (enemyDebuffs = new EffectList()); } set { enemyDebuffs = value; } }
        public EffectList MoveEffects { get { return moveEffects ?? (moveEffects = new EffectList()); } set { moveEffects = value; } }

        private static bool None(EffectList list) { return list == null || list.Count == 0; }
        private static EffectList Copy(EffectList list) { return None(list) ? null : list.Clone(); }

        public bool IsEmpty
        {
            get
            {
                return Damage == 0 && !Block && !RemoveAllDebuffs && None(selfBuffs) && None(selfDebuffs) && None(selfBuffsRemove) &&
                       None(selfDebuffsRemove) && None(enemyBuffs) && None(enemyDebuffs) && None(moveEffects);
            }
        }

        public BotIncoming Clone()
        {
            if (IsEmpty) { return new BotIncoming(); }
            return new BotIncoming
            {
                Damage = Damage,
                Block = Block,
                RemoveAllDebuffs = RemoveAllDebuffs,
                selfBuffs = Copy(selfBuffs),
                selfDebuffs = Copy(selfDebuffs),
                selfBuffsRemove = Copy(selfBuffsRemove),
                selfDebuffsRemove = Copy(selfDebuffsRemove),
                enemyBuffs = Copy(enemyBuffs),
                enemyDebuffs = Copy(enemyDebuffs),
                moveEffects = Copy(moveEffects)
            };
        }

        public override string ToString()
        {
            if (IsEmpty) { return "-"; }
            return $"dmg={Damage} block={Block} removeAllDebuffs={RemoveAllDebuffs} selfBuffs[{SelfBuffs}] selfDebuffs[{SelfDebuffs}] " +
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
        public bool CanReceiveEffects = true;   // Figurine.canReceiveEffects
        public bool TeamUnit;           // in its player's PlayerTeamUnits, so its cooldowns tick
        public int FreshEffects;        // Figurine.freshEffects, one bit per StatusEffects value

        public BotMove[] Moves;         // move1..move3
        public int[] CooldownKey;       // moveCooldowns is keyed by move asset: slots holding the same move share one entry
        public int[] Cooldowns;         // indexed by CooldownKey

        public StatusDict Buffs = new StatusDict();
        public StatusDict Debuffs = new StatusDict();
        public BotIncoming Incoming = new BotIncoming();
        public bool BlockAllHits;       // Impervious Bastion; only set while a fight resolves, so copies don't need it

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
