using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Unity.Netcode;
using System.Linq.Expressions;
using Unity.Mathematics;
using System;
// Tyler Arroyo
// Move Manager
// Manages all the attacking moves a unit can make
public class MoveManager : NetworkBehaviour
{
    #region Delegates
    public delegate void MoveHandler(string move, Multiplayer_Player attacker);
    public delegate void MoveManagerHandler();
    public delegate void ExternalMoveHandler(string moveName);
    #endregion

    #region Events
    public static event MoveHandler OnMoveUse;
    public static event MoveManagerHandler OnMoveEnd;
    public static event ExternalMoveHandler OnUseExternalMove;

    #endregion

    #region Gameplay Fields
    [SerializeField] private Multiplayer_Player localPlayer;
    private const float MoveDelay = 0.1f;
    #endregion

    // Start is called before the first frame update
    void Start()
    {
        Debug.Log("Subscribing to GameManager Initiate Moves!");
        Multiplayer_GameManager.InitiateMoves += UseMove;
        localPlayer = this.GetComponent<Multiplayer_Player>();

        Debug.Log("MOVE MANAGER : " + IsOwner);

        if (!localPlayer.IsLocalHuman) { return; }
        PlayerUI.OnPressExternalMoveButton += UseExternalMove;
    }

    // Update is called once per frame
    void Update()
    {
    }

    private void UseMove()
    {
        StartCoroutine(StartMoveCoroutine());
    }

    private IEnumerator StartMoveCoroutine()
    {
        yield return new WaitUntil(() => localPlayer.combatMove != null);

        yield return new WaitForSeconds(0.5f);

        OnMoveUse?.Invoke(localPlayer.combatMove.moveName, localPlayer);

        try
        {
            StartCoroutine(UseMoveCoroutine(localPlayer.combatMove, localPlayer.playerBattleFigure, localPlayer.enemyBattleFigure));
        }
        catch (System.Exception){}
    }

    IEnumerator UseMoveCoroutine(FigurineMove move, Figurine playerFigurine, Figurine enemyFigurine)
    {
        int playerFigurineAttack = GameRules.AttackWithBuffs(playerFigurine.attackStat,
            playerFigurine.buffs.ContainsKey(FigurineEffect.StatusEffects.AttackUp));
        int enemyFigurineAttack = enemyFigurine.attackStat;

        object[] parameters = new object[4] { playerFigurine, enemyFigurine, playerFigurineAttack, enemyFigurineAttack };
        string coroutineName = move.moveName.Replace(" ", "");
        yield return StartCoroutine(coroutineName, parameters);

        // Resets Move Cooldown
        playerFigurine.moveCooldowns[move] = move.moveCooldown;

        // Abilities
        // CheckForAbilities(move, playerFigurine, enemyFigurine);

        yield return new WaitForSeconds(1f);

        OnMoveEnd?.Invoke();
    }

    private void CheckForAbilities(FigurineMove move, Figurine playerFigurine, Figurine enemyFigurine)
    {
        if (playerFigurine.ability != null)
        {
            switch (playerFigurine.ability.abilityName)
            {
                case "Lifesteal":
                    // If the figurine uses an action move
                    if (move.moveType == FigurineMove.moveTypes.Action)
                    {
                        // Apply 1 stack of Lifesteal to the Figurine
                        playerFigurine.incomingEffect.SelfBuffsToApply.Add(FigurineEffect.StatusEffects.Lifesteal, 2);
                        playerFigurine.TakeEffect();
                    }
                    break;
                default:
                    break;
            }
        }
        
    }

    #region Moves
    // The move given to a figure that can't fight (isAbleToFight off, e.g. the rock). It does
    // nothing itself, but still resolves the other figure's queued effects like every move does:
    // without this, a Smokebomb or Block used against a rock stayed queued and fired in a later fight.
    IEnumerator EmptyMove(object[] parameters)
    {
        Figurine enemyFigurine = (Figurine)parameters[1];

        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator Slash(object[] parameters)
    {
        Figurine playerFigurine = (Figurine) parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int) (playerFigurineAttack * 1.0); 
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator Block(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];

        playerFigurine.incomingEffect.BlockIncomingDamage = true;
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator EmpoweredStrike(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 2.0);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator ShurikenThrow(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        for (int i = 0; i < 3; i++)
        {
            enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 0.5);
            enemyFigurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.Bleed, 1);

            yield return new WaitForSeconds(0.25f);

            enemyFigurine.TakeEffect();
        }
    }

    IEnumerator Smokebomb(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];

        playerFigurine.incomingEffect.SelfBuffsToApply.Add(FigurineEffect.StatusEffects.Stealth, 2);
        playerFigurine.incomingEffect.BlockIncomingDamage = true;
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator EnduringDefense(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];

        playerFigurine.incomingEffect.SelfBuffsToApply.Add(FigurineEffect.StatusEffects.DefenseUp, 3);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
        
    }

    IEnumerator ImperviousBastion(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];

        playerFigurine.blockAllHits = true;     // every hit this fight; Block only stops the first
        playerFigurine.incomingEffect.RemoveAllDebuffs = true;
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator RockSwing(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 1.0);
        if (UnityEngine.Random.Range(0,5) == 0)
        {
            //enemyFigurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.Stunned, 2);
        }
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator Earthquake(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 1.5);
        enemyFigurine.incomingEffect.moveEffects.Add(FigurineEffect.MoveEffects.Pushback, 1);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator ArcaneBlast(object[] parameters)
    {
        Figurine playerFigurine = (Figurine) parameters[0];
        Figurine enemyFigurine = (Figurine) parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 1.0);

        if (playerFigurine.ability.abilityName == "Lifesteal")
        {
            playerFigurine.incomingEffect.SelfBuffsToApply.Add(FigurineEffect.StatusEffects.Lifesteal, 1);
        }
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator DeceptiveEnergy(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        // BattleUI only allows this with Lifesteal stacks (GameRules.CanUseInFight); the
        // default keeps a stray call from throwing and leaving the fight unfinished
        int lifestealStacks = playerFigurine.buffs.GetValueOrDefault(FigurineEffect.StatusEffects.Lifesteal);
        enemyFigurine.incomingEffect.IncomingDamage += ((int)(playerFigurineAttack * 1.0)) * lifestealStacks;
        playerFigurine.incomingEffect.SelfBuffsToRemove.Add(FigurineEffect.StatusEffects.Lifesteal, lifestealStacks);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator ToxicBud(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 1.0);
        enemyFigurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.DefenseDown, 1);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator Ignite(object[] paramters)
    {
        Figurine playerFigurine = (Figurine)paramters[0];
        Figurine enemyFigurine = (Figurine)paramters[1];
        int playerFigurineAttack = (int)paramters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 1.0);
        enemyFigurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.Burn, 2);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    IEnumerator GrowingFlames(object[] parameters)
    {
        Figurine playerFigurine = (Figurine)parameters[0];
        Figurine enemyFigurine = (Figurine)parameters[1];
        int playerFigurineAttack = (int)parameters[2];

        enemyFigurine.incomingEffect.IncomingDamage += (int)(playerFigurineAttack * 1.0);
        enemyFigurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.Burn, 2);
        enemyFigurine.incomingEffect.moveEffects.Add(FigurineEffect.MoveEffects.GrowingFlames, 1);
        yield return new WaitForSeconds(MoveDelay);
        enemyFigurine.TakeEffect();
    }

    #endregion

    #region External Moves
    private void UseExternalMove(string selectedExternalMove)
    {
        Debug.Log("USING EXTERNAL MOVE");
        UseExternalMoveServerRpc(selectedExternalMove);
    }

    [ServerRpc]
    private void UseExternalMoveServerRpc(string selectedExternalMove, ServerRpcParams serverRpcParams = default)
    {
        // Re-checked here server-side regardless of what the UI already prevents
        if (!CanUseExternalMove(selectedExternalMove)) { return; }

        localPlayer.activeExternalMove = selectedExternalMove;

        if (!localPlayer.CheckAutomaticExternalMoves(selectedExternalMove))
        {
            UseExternalMoveClientRpc(selectedExternalMove, localPlayer.SelectedFigurine.name);
        }
    }

    // The bot's tap on an External Move button: the same checks, run on the server. Server only.
    public bool BotUseExternalMove(string selectedExternalMove)
    {
        if (!IsServer || !CanUseExternalMove(selectedExternalMove)) { return false; }

        localPlayer.activeExternalMove = selectedExternalMove;
        if (!localPlayer.CheckAutomaticExternalMoves(selectedExternalMove))
        {
            UseExternalMoveClientRpc(selectedExternalMove, localPlayer.SelectedFigurine.name);
        }
        return true;
    }

    // The same rules PlayerUI.DisplayExternalMove uses to show the button
    private bool CanUseExternalMove(string moveName)
    {
        Multiplayer_GameManager gameManager = Multiplayer_GameManager.Instance;
        Figurine figure = localPlayer.SelectedFigurine;

        // A player only gets one External Move use per turn, and only on their own turn,
        // once the infirmary animation is over
        if (gameManager.ExternalMoveUsedThisTurn || localPlayer.playerID != (int)gameManager.GameBattleState ||
            SectionManager.IsInfirmaryAnimating)
        {
            return false;
        }

        // Must be one of the player's figures, on the board (the bench includes the infirmary)
        if (figure == null || figure.Team != localPlayer.playerTeam || figure.CurrentSpacePos == null ||
            figure.CurrentSpacePos.transform.parent.name.Contains("Bench"))
        {
            return false;
        }

        // Must be one of that figure's own External Moves, and off cooldown
        foreach (FigurineMove move in new FigurineMove[] { figure.move1, figure.move2, figure.move3 })
        {
            if (move != null && move.moveName == moveName)
            {
                return move.moveType == FigurineMove.moveTypes.External &&
                       figure.moveCooldowns.ContainsKey(move) && figure.moveCooldowns[move] == 0;
            }
        }
        return false;
    }

    [ClientRpc]
    private void UseExternalMoveClientRpc(string selectedExternalMove, string figurineName)
    {
        localPlayer.activeExternalMove = selectedExternalMove;
        OnUseExternalMove?.Invoke(selectedExternalMove);
    }

    #endregion
}
