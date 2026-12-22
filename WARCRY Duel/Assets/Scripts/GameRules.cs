using System;
using System.Collections.Generic;

// Rules shared by the real game and the bot's model of it (Assets/Scripts/Bot), so each one
// lives in one place. Plain calculations only: no Unity objects, no networking, no timing.
public static class GameRules
{
    #region Damage
    // MoveManager: Attack Up multiplies the attack a move uses
    public static int AttackWithBuffs(int attackStat, bool hasAttackUp)
    {
        return hasAttackUp ? (int)(attackStat * 1.5) : attackStat;
    }

    // Figurine.TakeEffect: Defense Up doubles the base defense, Defense Down takes half of it (rounded up) away
    public static int Defense(int defenseStat, bool hasDefenseUp, bool hasDefenseDown)
    {
        int defense = defenseStat;
        if (hasDefenseUp) { defense += defenseStat; }
        if (hasDefenseDown) { defense -= (int)Math.Ceiling(defenseStat * 0.5); }
        return defense;
    }

    // Any hit that gets through does at least 1 damage
    public static int FinalDamage(int incomingDamage, int defense)
    {
        return incomingDamage > 0 ? Math.Max(1, incomingDamage - defense) : 0;
    }
    #endregion

    #region Status effects
    // Every status effect ticks (deals its damage, then loses a stack) at the END of its owner's
    // turn. One gained during that same turn skips that tick, so each stack always lasts through
    // the end of the owner's next turn, whoever's turn it was gained on. More stacks of an effect
    // the figure already has don't delay the ones it had.
    public static bool GainedOnOwnTurn(int owner, int playerWhoseTurnItIs) { return owner == playerWhoseTurnItIs; }

    public const int BurnDamage = 2;

    public static int BleedDamage(int totalHealth) { return (int)(totalHealth * 0.1); }

    // Fortification's rock stands through its owner's next three turns, blocking three enemy turns
    public const int RockDecayStacks = 3;

    // Decay knocks the figure out on the tick that takes its last stack
    public static bool DecayKnocksOut(int decayStacks) { return decayStacks - 1 == 0; }

    // A unit leaving the infirmary gets 1 stack of Wait, and can't move while it has any.
    public const int WaitStacksOnLeavingInfirmary = 1;

    public static bool WaitBlocksMovement(int waitStacks) { return waitStacks >= 1; }

    public static bool WaitBlocksMovement(Dictionary<FigurineEffect.StatusEffects, int> debuffs)
    {
        return debuffs != null && debuffs.TryGetValue(FigurineEffect.StatusEffects.Wait, out int stacks) && WaitBlocksMovement(stacks);
    }
    #endregion

    #region Fights
    // Growing Flames hits the burned figure's teammates next to it for the base attack
    // (no Attack Up) of the figure that used it, and gives them 2 stacks of Burn
    public static int GrowingFlamesSplashDamage(int userAttackStat) { return userAttackStat; }

    // The moves a figure can pick in a fight: off cooldown, not Passive or External, and
    // Deceptive Energy only with Lifesteal stacks to spend
    public static bool CanUseInFight(FigurineMove.moveTypes moveType, string moveName, int cooldown, int lifestealStacks)
    {
        if (cooldown > 0 || moveType == FigurineMove.moveTypes.Passive || moveType == FigurineMove.moveTypes.External) { return false; }
        if (moveName == "Deceptive Energy" && lifestealStacks <= 0) { return false; }
        return true;
    }
    #endregion

    #region Board
    // Figurine.GetPossiblePositions: the tiles reachable at each step (index 0 is one step
    // away), never through or onto an occupied tile. Null if the figure can't move at all.
    // A tile only skips ones already found at the step before, so it can appear at more than one step.
    public static List<T>[] ReachableTiles<T>(T start, int movementPoints, Func<T, IEnumerable<T>> neighbours, Func<T, bool> isOccupied)
    {
        if (movementPoints <= 0) { return null; }

        List<T>[] levels = new List<T>[movementPoints];
        for (int i = 0; i < levels.Length; i++) { levels[i] = new List<T>(); }

        foreach (T tile in neighbours(start))
        {
            if (!isOccupied(tile)) { levels[0].Add(tile); }
        }
        if (levels[0].Count == 0) { return null; }

        for (int i = 0; i < movementPoints - 1; i++)
        {
            foreach (T tile in levels[i])
            {
                foreach (T child in neighbours(tile))
                {
                    if (!levels[i].Contains(child) && !isOccupied(child)) { levels[i + 1].Add(child); }
                }
            }
        }
        return levels;
    }

    // Figurine.MovementSequence: the path a figure walks, as a shortest route through free tiles
    // only, so it leaves the bench through a spawn point that is actually open. Starts with
    // start and ends with end; null if end can't be reached within movementPoints steps.
    public static List<T> ShortestPath<T>(T start, T end, int movementPoints, Func<T, IEnumerable<T>> neighbours, Func<T, bool> isOccupied)
    {
        Dictionary<T, T> cameFrom = new Dictionary<T, T>();
        List<T> frontier = new List<T> { start };
        HashSet<T> seen = new HashSet<T> { start };

        for (int step = 0; step < movementPoints && frontier.Count > 0; step++)
        {
            List<T> next = new List<T>();
            foreach (T tile in frontier)
            {
                foreach (T child in neighbours(tile))
                {
                    if (seen.Contains(child) || isOccupied(child)) { continue; }
                    seen.Add(child);
                    cameFrom[child] = tile;
                    if (EqualityComparer<T>.Default.Equals(child, end))
                    {
                        List<T> path = new List<T> { end };
                        T current = end;
                        while (cameFrom.TryGetValue(current, out T previous))
                        {
                            path.Insert(0, previous);
                            current = previous;
                        }
                        return path;
                    }
                    next.Add(child);
                }
            }
            frontier = next;
        }
        return null;
    }

    // SectionManager.SendToInfirmary: a knocked-out figure goes in the bench's last slot. Looking
    // from that slot down, the first empty one is where the shuffle starts: every unit above it
    // moves down one. Returns that slot, or -1 if there's no room.
    public static int InfirmaryShuffleStart(int benchCount, Func<int, bool> isSlotOccupied)
    {
        for (int slot = benchCount - 1; slot > 0; slot--)
        {
            if (!isSlotOccupied(slot)) { return slot; }
        }
        return -1;
    }
    #endregion
}
