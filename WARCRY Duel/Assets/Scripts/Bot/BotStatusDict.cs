namespace WarcryBot
{
    // An int-to-int map that keeps the same entry order as the Dictionary<StatusEffects, int>
    // the game uses, so the model lists and ticks effects in the same order as the game. Like Dictionary, a removed entry's slot goes
    // on a free list, and the next new key takes the most recently freed slot.
    public sealed class StatusDict
    {
        private int[] keys;
        private int[] values;
        private bool[] used;
        private int slotCount;      // slots handed out so far, live or freed
        private int[] freeStack;    // freed slots, most recent on top
        private int freeCount;

        public int Count { get; private set; }

        public StatusDict() : this(4) { }

        public StatusDict(int capacity)
        {
            if (capacity < 1) { capacity = 1; }
            keys = new int[capacity];
            values = new int[capacity];
            used = new bool[capacity];
            freeStack = new int[capacity];
        }

        public StatusDict Clone()
        {
            StatusDict copy = new StatusDict(keys.Length);
            copy.CopyFrom(this);
            return copy;
        }

        // Turns this one into a copy of the other without making anything new, unless it's too small
        public void CopyFrom(StatusDict source)
        {
            slotCount = source.slotCount;
            freeCount = source.freeCount;
            Count = source.Count;
            if (slotCount == 0) { return; }
            if (keys.Length < slotCount)
            {
                int size = source.keys.Length;
                keys = new int[size];
                values = new int[size];
                used = new bool[size];
                freeStack = new int[size];
            }
            for (int i = 0; i < slotCount; i++)
            {
                keys[i] = source.keys[i];
                values[i] = source.values[i];
                used[i] = source.used[i];
            }
            for (int i = 0; i < freeCount; i++) { freeStack[i] = source.freeStack[i]; }
        }

        // Adds the entries, in order, to a position's key
        public long Key(long key)
        {
            for (int i = 0; i < slotCount; i++) { if (used[i]) { key = BotGameState.Mix(key, (long)keys[i] << 32 | (uint)values[i]); } }
            return key;
        }

        private int Find(int key)
        {
            for (int i = 0; i < slotCount; i++)
            {
                if (used[i] && keys[i] == key) { return i; }
            }
            return -1;
        }

        public bool ContainsKey(int key) { return Find(key) >= 0; }

        // The value, or 0 if the key is absent (GetValueOrDefault)
        public int Get(int key)
        {
            int slot = Find(key);
            return slot >= 0 ? values[slot] : 0;
        }

        // False if the key is already there, where Dictionary.Add would throw
        public bool Add(int key, int value)
        {
            if (Find(key) >= 0) { return false; }
            Insert(key, value);
            return true;
        }

        // The indexer's set: changes the value in place, or adds the key
        public void Set(int key, int value)
        {
            int slot = Find(key);
            if (slot >= 0) { values[slot] = value; }
            else { Insert(key, value); }
        }

        // The game's "Add, or += if it's already there"
        public void AddOrIncrease(int key, int value)
        {
            int slot = Find(key);
            if (slot >= 0) { values[slot] += value; }
            else { Insert(key, value); }
        }

        public bool Remove(int key)
        {
            int slot = Find(key);
            if (slot < 0) { return false; }
            used[slot] = false;
            freeStack[freeCount++] = slot;
            Count--;
            return true;
        }

        public void Clear()
        {
            if (slotCount == 0) { return; }
            for (int i = 0; i < slotCount; i++) { used[i] = false; }
            slotCount = 0;
            freeCount = 0;
            Count = 0;
        }

        // ElementAt(index), counting live entries in slot order
        public int KeyAt(int index) { return keys[SlotAt(index)]; }
        public int ValueAt(int index) { return values[SlotAt(index)]; }

        private int SlotAt(int index)
        {
            int seen = 0;
            for (int i = 0; i < slotCount; i++)
            {
                if (!used[i]) { continue; }
                if (seen == index) { return i; }
                seen++;
            }
            throw new System.ArgumentOutOfRangeException(nameof(index));
        }

        private void Insert(int key, int value)
        {
            int slot;
            if (freeCount > 0)
            {
                slot = freeStack[--freeCount];
            }
            else
            {
                if (slotCount == keys.Length) { Grow(); }
                slot = slotCount++;
            }
            keys[slot] = key;
            values[slot] = value;
            used[slot] = true;
            Count++;
        }

        private void Grow()
        {
            int size = keys.Length * 2;
            System.Array.Resize(ref keys, size);
            System.Array.Resize(ref values, size);
            System.Array.Resize(ref used, size);
            System.Array.Resize(ref freeStack, size);
        }

        // Rebuilds an exact slot layout read from a live Dictionary, holes included.
        // freeSlotsTopFirst lists the free list starting with the slot the next Add takes.
        public static StatusDict FromLayout(int[] slotKeys, int[] slotValues, bool[] slotUsed, int[] freeSlotsTopFirst)
        {
            StatusDict dict = new StatusDict(System.Math.Max(4, slotKeys.Length));
            for (int i = 0; i < slotKeys.Length; i++)
            {
                dict.keys[i] = slotKeys[i];
                dict.values[i] = slotValues[i];
                dict.used[i] = slotUsed[i];
                if (slotUsed[i]) { dict.Count++; }
            }
            dict.slotCount = slotKeys.Length;
            for (int i = freeSlotsTopFirst.Length - 1; i >= 0; i--)
            {
                dict.freeStack[dict.freeCount++] = freeSlotsTopFirst[i];
            }
            return dict;
        }

        public override string ToString()
        {
            System.Text.StringBuilder text = new System.Text.StringBuilder();
            for (int i = 0; i < slotCount; i++)
            {
                if (!used[i]) { continue; }
                if (text.Length > 0) { text.Append(' '); }
                text.Append(keys[i]).Append(':').Append(values[i]);
            }
            return text.ToString();
        }
    }
}
