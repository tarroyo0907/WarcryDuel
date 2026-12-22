using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;
using System;
using Microsoft.Win32.SafeHandles;
using UnityEngine.UI;
using System.Runtime.CompilerServices;
using static Multiplayer_GameManager;
using System.Linq;
using UnityEngine.UIElements;
using UnityEditor;
// Tyler Arroyo
// Figurine
// Figurine Object
public class Figurine : NetworkBehaviour
{
    #region Delegates
    public delegate void FigurineHandler(Figurine figure);
    public delegate void StatusEffectHandler(FigurineEffect.StatusEffects statusEffect);
    public delegate void MoveEffectHandler(Figurine sender, KeyValuePair<FigurineEffect.MoveEffects, int> moveEffect);
    #endregion

    #region Events
    public static event FigurineHandler OnStartMoving;
    public static event FigurineHandler OnStopMoving;
    public static event FigurineHandler DefeatedEvent;
    public static event FigurineHandler OnDefeatedByStatusEffect;
    public static event StatusEffectHandler InflictStatusEffectEvent;
    public static event MoveEffectHandler OnApplyMoveEffect;
    #endregion

    #region Data Fields
    [Header("\nData Fields")]
    public string figurineName;
    public int currentHealth;
    public int totalHealth;
    public int attackStat;
    public int defenseStat;
    public int movementPoints;
    public bool isSpawnable;
    public bool isAbleToFight;
    // Off for objects such as the Fortification rock: no healing, and no status effects
    // gained or lost, from fights or External Moves. Damage still lands. A status it starts
    // with (the rock's Decay) still ticks.
    public bool canReceiveEffects = true;
    public FigurineMove move1;
    public FigurineMove move2;
    public FigurineMove move3;
    public FigurineAbility ability;

    public FigurineEffect incomingEffect = new FigurineEffect();
    [NonSerialized] public bool blockAllHits;   // Impervious Bastion: blocks every hit until the fight ends
    public Dictionary<FigurineEffect.StatusEffects, int> buffs = new Dictionary<FigurineEffect.StatusEffects, int>();
    public Dictionary<FigurineEffect.StatusEffects, int> debuffs = new Dictionary<FigurineEffect.StatusEffects, int>();
    #endregion

    #region Gameplay Fields
    [Header("\nGameplay Fields")]
    [SerializeField] private GameObject currentSpacePos;
    [SerializeField] private string team;
    [SerializeField] private List<GameObject> possibleTargets = new List<GameObject>();
    [SerializeField] private List<Tile>[] possiblePositions;

    [SerializeField] private bool isMoving = false;
    public bool IsMoving { get { return isMoving; } }
    [SerializeField] public bool isDefeated = false;

    [SerializeField] private Quaternion originalRotation;

    [SerializeField] public UnityEngine.UI.Slider healthBar;
    [SerializeField] private TMPro.TextMeshProUGUI movementPointText;


    public Dictionary<FigurineMove, int> moveCooldowns;

    // Effects gained during this figure's owner's current turn, which skip the tick at the end of
    // it (GameRules.GainedOnOwnTurn). Only the server's copy is used.
    public readonly HashSet<FigurineEffect.StatusEffects> freshEffects = new HashSet<FigurineEffect.StatusEffects>();
    #endregion

    #region Properties
    // Properties
    public GameObject CurrentSpacePos { get { return currentSpacePos; } set { currentSpacePos = value; } }
    public List<Tile>[] PossiblePositions { get { return possiblePositions; } set { possiblePositions = value; } }
    public List<GameObject> PossibleTargets { get { return possibleTargets; } set { possibleTargets = value; } }
    public string Team { get { return team; } set { team = value; } }
    #endregion

    #region Base Methods
    // Start is called before the first frame update
    void Start()
    {
        // Update Figurine UI
        try
        {
            // Updating Health Bar
            healthBar.maxValue = totalHealth;
            healthBar.value = currentHealth;

            // Update Movement Points
            movementPointText.text = movementPoints.ToString();
        }
        catch (Exception)
        {
            Debug.Log("No Healthbar or No MovementPoint UI Detected!");
        }

        #region Subscribing to Events
        // Subscribing to Events
        Multiplayer_Player.OnBattleStart += DisableFigurineHealthBar;
        Multiplayer_GameManager.EndCombatEvent += EnableFigurineHealthBar;
        Multiplayer_GameManager.EndCombatEvent += StopBlockingAllHits;

        int figureOwnerID = int.Parse(team.Replace("Player ", ""));
        // Offline, the host also ticks the bot's figures: there's no second client to
        if (OfflineMatch.IsActive || OfflineMatch.LocalPlayerID == figureOwnerID)
        {
            Multiplayer_GameManager.OnChangeTurn += InflictStatusEffect;
        }
        
        Multiplayer_GameManager.OnChangeTurn += ClearPossibleTargets;
        // Multiplayer_GameManager.OnChangeTurn += MovementPenalty;
        PlayerUI.OnEndTurn += ClearPossibleTargets;
        #endregion

        // Populate Move Cooldowns Dictionary
        try
        {
            moveCooldowns = new Dictionary<FigurineMove, int>();
            moveCooldowns.TryAdd(move1, 0);
            moveCooldowns.TryAdd(move2, 0);
            moveCooldowns.TryAdd(move3, 0);
        }
        catch (ArgumentNullException)
        {
        }

        UpdateGameplayValuesClientRpc(currentSpacePos.name, team, originalRotation);
    }

    // Update is called once per frame
    void Update()
    {

    }

    // Every one of these is subscribed in Start(); a destroyed figurine that
    // never unsubscribes stays in these static events' invocation lists
    // forever. If invoking it then throws - e.g. InflictStatusEffect calling
    // an RPC on a figurine whose NetworkObject has already been despawned -
    // every subscriber registered after it in that list silently stops being
    // invoked too, from that point on for the rest of the game, not just
    // this one firing. This is what broke Decay ticking for the Fortification
    // rock wall on its second cast: the destroyed first rock's still-subscribed
    // InflictStatusEffect threw when invoked, blocking everyone subscribed
    // after it. Unsubscribing something that was never subscribed on this
    // process (e.g. a battle stand-in, whose Figurine component is disabled
    // before Start() can run) is a safe no-op.
    private void OnDestroy()
    {
        Multiplayer_Player.OnBattleStart -= DisableFigurineHealthBar;
        Multiplayer_GameManager.EndCombatEvent -= EnableFigurineHealthBar;
        Multiplayer_GameManager.EndCombatEvent -= StopBlockingAllHits;
        Multiplayer_GameManager.OnChangeTurn -= InflictStatusEffect;
        Multiplayer_GameManager.OnChangeTurn -= ClearPossibleTargets;
        PlayerUI.OnEndTurn -= ClearPossibleTargets;
    }
    #endregion

    #region Inflict Status Effect
    public void InflictStatusEffect(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        // At the end of the owner's turn
        int figureOwnerID = int.Parse(team.Replace("Player ", ""));
        if (figureOwnerID == (int) previousState)
        {
            InflictStatusEffectServerRpc();
        }
    }

    [ServerRpc(RequireOwnership = false)]
    private void InflictStatusEffectServerRpc(ServerRpcParams serverRpcParams = default)
    {
        // Loops over copies: a tick can remove its effect, which would make an index-based
        // loop skip the effect after it
        // Effects gained during the turn that just ended wait for the next one
        // Inflicts all Buffs
        foreach (FigurineEffect.StatusEffects statusEffect in buffs.Keys.ToList())
        {
            if (freshEffects.Contains(statusEffect)) { continue; }

            // Inflict Status Effect On Server
            StartCoroutine(InflictBuffCoroutine((int)statusEffect));

            // Inflict Status Effect on Clients
            InflictBuffClientRpc((int)statusEffect);
        }

        // Inflicts All Debuffs
        foreach (FigurineEffect.StatusEffects statusEffect in debuffs.Keys.ToList())
        {
            if (freshEffects.Contains(statusEffect)) { continue; }

            // Inflict Status Effect On Server
            StartCoroutine(InflictDebuffCoroutine((int)statusEffect));

            // Inflict Status Effect on Clients
            InflictDebuffClientRpc((int)statusEffect);
        }

        freshEffects.Clear();
    }

    // Every status effect a figure gains goes through these, so it's known when it was gained
    public void GainBuff(FigurineEffect.StatusEffects effect, int stacks) { GainEffect(buffs, effect, stacks); }
    public void GainDebuff(FigurineEffect.StatusEffects effect, int stacks) { GainEffect(debuffs, effect, stacks); }

    private void GainEffect(Dictionary<FigurineEffect.StatusEffects, int> effects, FigurineEffect.StatusEffects effect, int stacks)
    {
        if (!effects.ContainsKey(effect) &&
            GameRules.GainedOnOwnTurn(int.Parse(team.Replace("Player ", "")), (int)Multiplayer_GameManager.Instance.GameBattleState))
        {
            freshEffects.Add(effect);
        }
        effects[effect] = effects.GetValueOrDefault(effect) + stacks;
    }

    [ClientRpc]
    private void InflictBuffClientRpc(int statusEffectEnum)
    {
        if (IsHost) { return; }    // Already ticked by InflictStatusEffectServerRpc
        StartCoroutine(InflictBuffCoroutine(statusEffectEnum));
    }

    [ClientRpc]
    private void InflictDebuffClientRpc(int statusEffectEnum)
    {
        if (IsHost) { return; }    // Already ticked by InflictStatusEffectServerRpc
        StartCoroutine(InflictDebuffCoroutine(statusEffectEnum));
    }

    IEnumerator InflictBuffCoroutine(int statusEffectEnum)
    {
        // Inflicts all the status effects that the figurine currently has
        FigurineEffect.StatusEffects statusEffect = (FigurineEffect.StatusEffects)statusEffectEnum;
        switch (statusEffect)
        {
            case FigurineEffect.StatusEffects.Stealth:
                break;

            default:
                break;
        }

        // Decrements the Status Effect Stack by 1
        if (FigurineEffect.PersistentEffects.Contains(statusEffect))
        {
            yield break;
        }

        buffs[statusEffect]--;

        if (buffs[statusEffect] == 0)
        {
            buffs.Remove(statusEffect);
        }

        // Invokes the Status Effect Event and runs on clients side
        InflictStatusEffectEvent?.Invoke(statusEffect);

        yield return new WaitForSeconds(0.5f);

        // Check if the figurine has been defeated due to the status effect
        if (currentHealth <= 0)
        {
            currentHealth = 0;
            Defeated();
            OnDefeatedByStatusEffect?.Invoke(this);
        }
    }

    IEnumerator InflictDebuffCoroutine(int statusEffectEnum)
    {
        // Inflicts all the status effects that the figurine currently has
        FigurineEffect.StatusEffects statusEffect = (FigurineEffect.StatusEffects)statusEffectEnum;
        switch (statusEffect)
        {
            case FigurineEffect.StatusEffects.Bleed:
                // Take Bleed Damage
                currentHealth -= GameRules.BleedDamage(totalHealth);
                healthBar.value = currentHealth;
                break;

            case FigurineEffect.StatusEffects.Freeze:
                break;

            case FigurineEffect.StatusEffects.Burn:
                // Take Burn Damage
                currentHealth -= GameRules.BurnDamage;
                healthBar.value = currentHealth;
                break;
            case FigurineEffect.StatusEffects.Decay:
                // Going to Decay
                if (GameRules.DecayKnocksOut(debuffs[statusEffect]))
                {
                    currentHealth = 0;
                }
                break;

            default:
                break;
        }

        // Decrements the Status Effect Stack by 1
        if (FigurineEffect.PersistentEffects.Contains(statusEffect))
        {
            yield break;
        }

        debuffs[statusEffect]--;

        if (debuffs[statusEffect] == 0)
        {
            debuffs.Remove(statusEffect);
        }

        // Invokes the Status Effect Event and runs on clients side
        InflictStatusEffectEvent?.Invoke(statusEffect);

        yield return new WaitForSeconds(0.5f);

        // Check if the figurine has been defeated due to the status effect
        if (currentHealth <= 0)
        {
            currentHealth = 0;
            Defeated();
            OnDefeatedByStatusEffect?.Invoke(this);
        }
    }
    #endregion

    private void StopBlockingAllHits() { blockAllHits = false; }

    public void TakeEffect()
    {

        // Check for Status Effects
        #region Status Effect Conditions
        if (buffs.ContainsKey(FigurineEffect.StatusEffects.Stealth))
        {
            if (buffs[FigurineEffect.StatusEffects.Stealth] >= 1)
            {
                incomingEffect.BlockIncomingDamage = true;
            }
        }

        if (blockAllHits) { incomingEffect.BlockIncomingDamage = true; }

        int figurineDefense = GameRules.Defense(defenseStat,
            buffs.ContainsKey(FigurineEffect.StatusEffects.DefenseUp),
            debuffs.ContainsKey(FigurineEffect.StatusEffects.DefenseDown));
        #endregion

        // If the figure blocks all incoming damage, set incoming damage to 0
        if (incomingEffect.BlockIncomingDamage)
        {
            incomingEffect.IncomingDamage = 0;
            incomingEffect.EnemyDebuffsToApply.Clear();
        }

        // Prevents incoming damage from going below 0
        if (incomingEffect.IncomingDamage < 0)
        {
            incomingEffect.IncomingDamage = 0;
        }

        // Reduces current health by the specified damage
        int finalDamage = GameRules.FinalDamage(incomingEffect.IncomingDamage, figurineDefense);

        currentHealth -= finalDamage;
        healthBar.value = currentHealth;
        if (incomingEffect.IncomingDamage != 0)
        {
            StartCoroutine(TakeDamageAnimation());
        }
        

        // Appends the self status effects first. A figure that can't receive effects skips every
        // status change below, gained or removed.
        if (canReceiveEffects)
        {
        // Impervious Bastion: wipes the debuffs it already had, Wait included
        if (incomingEffect.RemoveAllDebuffs) { debuffs.Clear(); }

        foreach (KeyValuePair<FigurineEffect.StatusEffects, int> selfBuff in incomingEffect.SelfBuffsToApply)
        {
            GainBuff(selfBuff.Key, selfBuff.Value);
        }

        foreach (KeyValuePair<FigurineEffect.StatusEffects, int> selfDebuff in incomingEffect.SelfDebuffsToApply)
        {
            GainDebuff(selfDebuff.Key, selfDebuff.Value);
        }

        foreach (KeyValuePair<FigurineEffect.StatusEffects, int> selfBuff in incomingEffect.SelfBuffsToRemove)
        {
            try
            {
                buffs.Remove(selfBuff.Key);
            }
            catch (Exception) {}
        }

        foreach (KeyValuePair<FigurineEffect.StatusEffects, int> selfDebuff in incomingEffect.SelfDebuffsToRemove)
        {
            try
            {
                debuffs.Remove(selfDebuff.Key);
            }
            catch (Exception) {}

        }


        // Appends the enemies status effects after
        foreach (KeyValuePair<FigurineEffect.StatusEffects, int> enemyBuff in incomingEffect.EnemyBuffsToApply)
        {
            GainBuff(enemyBuff.Key, enemyBuff.Value);
        }

        foreach (KeyValuePair<FigurineEffect.StatusEffects, int> enemyDebuff in incomingEffect.EnemyDebuffsToApply)
        {
            GainDebuff(enemyDebuff.Key, enemyDebuff.Value);
        }
        }

        // Appends Move Effects Next
        foreach (KeyValuePair<FigurineEffect.MoveEffects, int> incomingMoveEffect in incomingEffect.moveEffects)
        {
            OnApplyMoveEffect?.Invoke(this, incomingMoveEffect);
        }

        // Checks if the figure's health is below 0 and therefore defeated
        if (currentHealth <= 0)
        {
            // Prevents current health from going below 0
            currentHealth = 0;
            Defeated();
        }

        // Resets the incoming effect to it's default state.
        incomingEffect = new FigurineEffect();
    }

    public void Defeated()
    {
        isDefeated = true;
        buffs.Clear();
        debuffs.Clear();
        DefeatedEvent?.Invoke(this);
    }

    public IEnumerator MovementSequence(Tile endingPoint)
    {
        OnStartMoving?.Invoke(this);
        // The shortest route through free tiles only. The old depth-first search took the first
        // route it found, even through an occupied tile, so a unit leaving the bench could walk
        // out of a blocked spawn point when only the other one was open.
        GameObject[] figurines = GameObject.FindGameObjectsWithTag("Figurine");
        bool IsOccupied(Tile tile)
        {
            foreach (GameObject figure in figurines)
            {
                Figurine other = figure.GetComponent<Figurine>();
                if (other != this && other.CurrentSpacePos == tile.gameObject) { return true; }
            }
            return false;
        }
        Tile startingPoint = currentSpacePos.GetComponent<Tile>();
        List<Tile> tilePath = GameRules.ShortestPath(startingPoint, endingPoint, movementPoints, tile => tile.AccessibleTiles, IsOccupied)
            ?? new List<Tile> { startingPoint, endingPoint };
        for (int i = 0; i < tilePath.Count - 1; i++)
        {
            StartCoroutine(MoveFigure(tilePath[i], tilePath[i + 1], 1f));
            yield return new WaitUntil(() => isMoving == false);
        }

        // Grabs Possible Targets that the Figurine can attack
        GetPossibleTargets();

        // Checks for Surround Kill
        CheckForSurroundKill();

        // Invokes the Stop Moving Event
        OnStopMoving?.Invoke(this);
        FigureStopMovingClientRpc();
        yield break;
    }

    [ClientRpc]
    private void FigureStopMovingClientRpc()
    {
        if (IsHost) { return; }    // Already invoked by MovementSequence
        // Invokes the Figure Stop Moving Event on both clients
        OnStopMoving.Invoke(this);
    }

    public IEnumerator MoveFigure(Tile startingPoint, Tile endingPoint, float height)
    {
        isMoving = true;
        float timerCount = 0;
        Vector3 startingPos = startingPoint.gameObject.transform.position;
        Vector3 endingPos = endingPoint.gameObject.transform.position;
        Vector3 controlPos = (startingPos + ((endingPos - startingPos) / 2) + Vector3.up * height);
        Vector3 m1 = startingPos;
        Vector3 m2 = endingPos;
        while (timerCount < 1)
        {
            yield return new WaitForEndOfFrame();
            timerCount += 1.5f * Time.deltaTime;
            m1 = Vector3.Lerp(startingPos, controlPos, timerCount);
            m2 = Vector3.Lerp(controlPos, endingPos, timerCount);
            transform.position = Vector3.Lerp(m1, m2, timerCount);
        }
        isMoving = false;
        currentSpacePos = endingPoint.gameObject;
        UpdateFigurePositionClientRpc(currentSpacePos.name);
    }

    [ClientRpc]
    public void UpdateFigurePositionClientRpc(string newSpacePosName)
    {
        // Both benches reuse the same slot names, so a lookup by name could replace
        // the host's correct space with the other player's
        if (IsHost) { return; }

        currentSpacePos = GameObject.Find(newSpacePosName);
    }

    public List<Tile>[] GetPossiblePositions()
    {
        Tile parentTile = currentSpacePos != null ? currentSpacePos.GetComponent<Tile>() : null;
        if (parentTile == null)
        {
            Debug.Log($"Couldn't grab the Tile Component of {currentSpacePos?.name}");
            possiblePositions = null;
            return null;
        }

        // Compares the tile objects themselves: the two benches reuse slot names, so comparing
        // names would let a figure on one bench block the other bench's slot
        GameObject[] Figurines = GameObject.FindGameObjectsWithTag("Figurine");
        bool IsOccupied(Tile tile)
        {
            foreach (GameObject figure in Figurines)
            {
                if (figure.GetComponent<Figurine>().CurrentSpacePos == tile.gameObject) { return true; }
            }
            return false;
        }

        possiblePositions = GameRules.ReachableTiles(parentTile, movementPoints, tile => tile.AccessibleTiles, IsOccupied);
        return possiblePositions;
    }

    public List<GameObject> GetPossibleTargets()
    {
        List<GameObject> possibleTargets = new List<GameObject>();

        // Grabs the Tile Component of this figurine's current space
        Tile currentTile = null;
        try
        {
            currentTile = currentSpacePos.GetComponent<Tile>();
        }
        catch (System.Exception)
        {
            Debug.Log($"Couldn't grab the Tile Component of {currentSpacePos.name}");
        }

        // Grabs all the figurines on the board
        GameObject[] Figurines = GameObject.FindGameObjectsWithTag("Figurine");

        // Checks each accessible tile connecting to the parent tile
        foreach (Tile possibleTargetTile in currentTile.AccessibleTiles)
        {
            foreach (GameObject figure in Figurines)
            {
                // Checks if the figure is an enemy
                if (figure.GetComponent<Figurine>().team != this.team)
                {
                    if (figure.GetComponent<Figurine>().CurrentSpacePos == possibleTargetTile.gameObject)
                    {
                        if (figure.GetComponent<Figurine>().isDefeated == false)
                        {
                            // Adds figure as a possible target
                            possibleTargets.Add(figure);
                        }
                    }
                }
            }
        }

        // Returns list of possible targets
        this.possibleTargets = possibleTargets;
        return possibleTargets;

    }

    public void CheckForSurroundKill()
    {
        List<GameObject> surroundingEnemies = GetPossibleTargets();
        List<GameObject> defeatedEnemies = new List<GameObject>();
        foreach (GameObject enemy in surroundingEnemies)
        {
            Figurine enemyFigurine = enemy.GetComponent<Figurine>();
            if (enemyFigurine.GetPossibleTargets().Count == enemyFigurine.currentSpacePos.GetComponent<Tile>().AccessibleTiles.Count)
            {
                enemyFigurine.Defeated();
                defeatedEnemies.Add(enemy);
            }
        }

        foreach (GameObject enemy in defeatedEnemies)
        {
            this.possibleTargets.Remove(enemy);
        }


    }

    public void ActivateAbility()
    {
        // Checks if the figurine has an ability
        if (ability != null)
        {
            // Check what ability the figurine has an activate it
            switch (ability.name)
            {
                case "Lifesteal":

                    break;
                default:
                    break;

            }
        }
    }

    public IEnumerator TakeDamageAnimation()
    {
        // Get MeshRenderer Component
        SkinnedMeshRenderer figureMeshRenderer = GetComponentInChildren<SkinnedMeshRenderer>();

        if (figureMeshRenderer == null)
        {
            yield break;
        }

        // Store original color before flashing red
        Color originalColor = figureMeshRenderer.material.color;
        figureMeshRenderer.material.color = Color.red;

        yield return new WaitForSeconds(0.2f);

        figureMeshRenderer.material.color = originalColor;
    }

    private void MovementPenalty(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        if (Multiplayer_GameManager.Instance.currentTurn == 1)
        {
            movementPoints--;
            if (movementPointText != null)
            {
                // Update Movement Points
                movementPointText.text = movementPoints.ToString();
            }
        }
        else
        {
            movementPoints++;
            if (movementPointText != null)
            {
                // Update Movement Points
                movementPointText.text = movementPoints.ToString();
            }
            Multiplayer_GameManager.OnChangeTurn -= MovementPenalty;
        }

    }

    #region Helper Methods
    // Whether this figure may pick the move in a fight (GameRules.CanUseInFight)
    public bool CanUseInFight(FigurineMove move)
    {
        if (move == null || moveCooldowns == null || !moveCooldowns.TryGetValue(move, out int cooldown)) { return false; }
        return GameRules.CanUseInFight(move.moveType, move.moveName, cooldown,
            buffs.GetValueOrDefault(FigurineEffect.StatusEffects.Lifesteal));
    }

    // Whether a Wait debuff stops this figure moving right now
    public bool IsWaiting { get { return GameRules.WaitBlocksMovement(debuffs); } }

    // Whether this figure may start a fight from where it stands: never from the bench or the
    // infirmary (both sit under a "Player N Bench" object), never if it can't fight (the rock).
    // Used both for the attack itself and for the red target particles, so they always agree.
    public bool CanStartFight
    {
        get { return isAbleToFight && currentSpacePos != null && !currentSpacePos.transform.parent.name.Contains("Bench"); }
    }

    public void StoreOriginalAlignment()
    {
        // Stores its original alignment for later reference
        originalRotation = transform.rotation;
    }

    public void ReturnToOriginalAlignment()
    {
        // Returns its rotation to its original alignment
        transform.rotation = originalRotation;
    }

    public void EnableFigurineHealthBar(Multiplayer_Player player)
    {
        EnableFigurineHealthBar();
    }

    public void EnableFigurineHealthBar()
    {
        if (healthBar != null)
        healthBar.gameObject.SetActive(true);
    }

    public void DisableFigurineHealthBar(Multiplayer_Player player)
    {
        DisableFigurineHealthBar();
    }

    public void DisableFigurineHealthBar()
    {
        if (healthBar != null)
        healthBar.gameObject.SetActive(false);
    }

    [ClientRpc]
    public void UpdateGameplayValuesClientRpc(string currentSpacePos, string teamName, Quaternion originalRotation)
    {
        if (IsHost) { return; }    // Already set, see UpdateFigurePositionClientRpc

        this.currentSpacePos = GameObject.Find(currentSpacePos);
        this.team = teamName;
        this.originalRotation = originalRotation;
    }

    public void ClearPossibleTargets(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        ClearPossibleTargets();
    }

    public void ClearPossibleTargets()
    {
        possibleTargets.Clear();
    }

    #endregion
}
