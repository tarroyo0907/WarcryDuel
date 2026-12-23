using System.Collections;
using System.Collections.Generic;

using Unity.Netcode;

using UnityEngine;

using static Multiplayer_GameManager;
// Tyler Arroyo
// Section Manager
// Manages the bench/infirmary section of a team
public class SectionManager : NetworkBehaviour
{
    public delegate void InfirmaryDelegate();

    public static event InfirmaryDelegate OnSendUnitsToInfirmary;

    // Knocked-out figures walking to the infirmary and the bench shuffling down. Nobody moves,
    // attacks, uses an External Move or ends the turn until this is over, so players can see
    // what happened. Every peer runs the animation, so each can check this locally.
    private static SectionManager instance;
    private int infirmaryAnimations;
    public static bool IsInfirmaryAnimating { get { return instance != null && instance.infirmaryAnimations > 0; } }

    #region Data Fields
    // Data Fields
    [SerializeField] private List<Figurine> defeatedFigurines = new List<Figurine>();
    #endregion

    #region Base Methods
    // Start is called before the first frame update
    void Start()
    {
        instance = this;
        Figurine.DefeatedEvent += FigureDefeated;
        Figurine.OnDefeatedByStatusEffect += SendUnitsToInfirmary;
        Multiplayer_GameManager.EndCombatEvent += SendUnitsToInfirmary;
        Multiplayer_GameManager.SplashDamageEvent += SendUnitsToInfirmary;
        PlayerUI.OnEndTurn += SendUnitsToInfirmary;
        Multiplayer_Player.OnCompletedExternalMove += SendUnitsToInfirmary;
        Figurine.OnStopMoving += SendUnitsToInfirmary;
    }

    // Update is called once per frame
    void Update()
    {
        
    }
    #endregion

    private void FigureDefeated(Figurine figurine)
    {
        // Adds the defeated figurine to a list of defeated figurines this turn
        defeatedFigurines.Add(figurine);
    }

    private void SendUnitsToInfirmary(Multiplayer_Player player)
    {
        SendUnitsToInfirmary();
    }

    private void SendUnitsToInfirmary(Figurine figurine)
    {
        SendUnitsToInfirmary();
    }

    private void SendUnitsToInfirmary()
    {
        OnSendUnitsToInfirmary?.Invoke();

        // Iterates through each defeated figurine to send them to the infirmary
        for (int i = 0; i < defeatedFigurines.Count; i++)
        {
            Figurine figurine = defeatedFigurines[i];
            if (figurine == null)
            {
                continue;
            }

            if (figurine.isSpawnable)
            {
                if (IsServer)
                {
                    figurine.GetComponent<NetworkObject>().Despawn();
                }
                continue;
            }

            StartCoroutine(SendToInfirmary(figurine));
        }

        // Clears the list of defeated figures for this turn
        defeatedFigurines.Clear();
    }

    /// <summary>
    /// Transfers a figurine to its infirmary.
    /// </summary>
    /// <param name="figurine"> Figurine to send to Infirmary.</param>
    IEnumerator SendToInfirmary(Figurine figurine)
    {
        infirmaryAnimations++;
        try
        {
            yield return SendToInfirmaryAnimated(figurine);
        }
        finally
        {
            infirmaryAnimations--;
        }
    }

    private IEnumerator SendToInfirmaryAnimated(Figurine figurine)
    {
        const int FigureBenchCount = 8;
        MatchLog.Note($"{MatchLog.ShortName(figurine)} is knocked out");
        figurine.currentHealth = figurine.totalHealth;
        figurine.healthBar.value = figurine.currentHealth;
        UpdateFigureHPClientRpc(figurine.name);
        figurine.isDefeated = false;

        // Grabs the bench that the figure will be moved to
        GameObject figureBench = GameObject.Find(figurine.Team == "Player 1" ? "Player 1 Bench" : "Player 2 Bench");
        if (figureBench == null) { yield break; }

        // Grabs a list of all the other figures on the same team
        List<Figurine> playerFigures = new List<Figurine>();
        foreach (GameObject figure in GameObject.FindGameObjectsWithTag("Figurine"))
        {
            Figurine other = figure.GetComponent<Figurine>();
            if (other != null && other.Team == figurine.Team && other != figurine) { playerFigures.Add(other); }
        }

        Figurine UnitAt(int slot)
        {
            GameObject slotObject = figureBench.transform.GetChild(slot).gameObject;
            foreach (Figurine other in playerFigures)
            {
                if (other.CurrentSpacePos == slotObject) { return other; }
            }
            return null;
        }

        int emptySlot = GameRules.InfirmaryShuffleStart(FigureBenchCount, slot => UnitAt(slot) != null);
        if (emptySlot < 0) { yield break; }

        // Plans the whole shuffle now and records every new position straight away, so a second
        // figure knocked out in the same flush sees this one's result, and the Wait debuff is
        // in place before the turn changes. Only the animations play out over time.
        List<(Figurine unit, Tile from, Tile to)> shuffle = new List<(Figurine, Tile, Tile)>();
        for (int slot = emptySlot + 1; slot < FigureBenchCount; slot++)
        {
            Figurine unitFigure = UnitAt(slot);
            if (unitFigure == null) { continue; }
            Tile from = figureBench.transform.GetChild(slot).GetComponent<Tile>();
            Tile to = figureBench.transform.GetChild(slot - 1).GetComponent<Tile>();
            shuffle.Add((unitFigure, from, to));
        }
        foreach ((Figurine unit, Tile from, Tile to) move in shuffle)
        {
            // The unit leaving the infirmary sits out its owner's next turn
            if (move.from.name == "Infirmary")
            {
                move.unit.debuffs.Remove(FigurineEffect.StatusEffects.Wait);     // never more than this one
                move.unit.GainDebuff(FigurineEffect.StatusEffects.Wait, GameRules.WaitStacksOnLeavingInfirmary);
            }
            move.unit.CurrentSpacePos = move.to.gameObject;
        }

        Tile startingTile = figurine.CurrentSpacePos.GetComponent<Tile>();
        Tile endingTile = figureBench.transform.GetChild(FigureBenchCount - 1).GetComponent<Tile>();
        figurine.CurrentSpacePos = endingTile.gameObject;

        foreach ((Figurine unit, Tile from, Tile to) move in shuffle)
        {
            StartCoroutine(move.unit.MoveFigure(move.from, move.to, 3f));
            yield return new WaitForSeconds(1f);
        }
        yield return StartCoroutine(figurine.MoveFigure(startingTile, endingTile, 3f));
    }

    [ClientRpc]
    public void UpdateFigureHPClientRpc(string figurineName)
    {
        Debug.Log("Updating Figure HP Client RPC : " + figurineName);
        try
        {
            GameObject selectedFigurine = GameObject.Find(figurineName);
            Figurine figurine = selectedFigurine.GetComponent<Figurine>();

            figurine.currentHealth = figurine.totalHealth;
            figurine.healthBar.value = figurine.currentHealth;
            figurine.buffs.Clear();
            figurine.debuffs.Clear();
            Debug.Log("Finished Updating Figure HP!");
        }
        catch (System.Exception)
        {
        }
        
    }
}
