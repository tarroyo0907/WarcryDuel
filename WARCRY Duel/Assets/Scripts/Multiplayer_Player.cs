using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;

using Unity.Netcode;

using UnityEngine;

using static Multiplayer_GameManager;
// Tyler Arroyo
// Multiplayer Player Class
// Manages the Player Class for Multiplayer Battles
public class Multiplayer_Player : NetworkBehaviour
{
    #region Delegates
    public delegate void DefaultHandler();
    public delegate void PlayerHandler(Multiplayer_Player player);
    public delegate void FigurineHandler(Figurine figurine);
    public delegate void BattleHandler(Figurine attackerFigure, Figurine enemyFigure, ulong attackerID);
    public delegate void AnnouncementHandler(string announcement);
    #endregion

    #region Event Initialization
    public static event PlayerHandler PlayerSceneLoad;
    public static event PlayerHandler PrepareGame;
    public static event PlayerHandler SelectOwnFigurine;
    public static event PlayerHandler SelectEnemyFigurine;
    public static event PlayerHandler OnFigureMoved;
    public static event PlayerHandler OnFigureStartMoving;
    public static event PlayerHandler OnFigureStopMoving;
    public static event PlayerHandler TurnStart;
    public static event PlayerHandler OnEndTurn;
    public static event PlayerHandler OnBattleStart;
    public static NetworkSceneManager.OnLoadCompleteDelegateHandler sceneLoadedDelegate;
    public static event BattleHandler UpdateBattleFigures;
    public static event PlayerHandler FindingPossibleTargets;
    public static event PlayerHandler OnCompletedMoveEffect;
    public static event PlayerHandler OnCompletedExternalMove;
    public static event PlayerHandler OnCancelledExternalMove;
    public static event PlayerHandler OnPartyLoaded;
    public static event AnnouncementHandler ExternalMoveAnnouncement;
    public static event FigurineHandler OnHealEffectTriggered;
    #endregion

    #region Data Fields
    [Header("Player Team")]
    [SerializeField] private List<GameObject> playerTeamPrefabs = new List<GameObject>();
    [SerializeField] private List<NetworkObjectReference> playerTeamUnits = new List<NetworkObjectReference>();
    #endregion

    #region Gameplay Fields
    [SerializeField] public Figurine selectedFigurine;
    [SerializeField] public int playerID;
    [SerializeField] public bool isHighlightingPositions;
    [SerializeField] public string playerTeam;
    public Figurine playerBattleFigure;
    public Figurine enemyBattleFigure;
    public bool canInteract = true;
    private bool hasFigurineStartedMoving = false;
    private bool isPushingBack = false;

    public FigurineMove combatMove;
    public Dictionary<FigurineEffect.MoveEffects, int> moveEffects = new Dictionary<FigurineEffect.MoveEffects, int>();
    public string activeExternalMove;
    #endregion

    #region Properties
    public List<GameObject> PlayerTeamPrefabs { get { return playerTeamPrefabs; } }
    public List<NetworkObjectReference> PlayerTeamUnits { get { return playerTeamUnits; } set { playerTeamUnits = value; } }
    public Figurine SelectedFigurine { get { return selectedFigurine; } }
    public bool IsHighlightingPositions { get { return isHighlightingPositions; } set { isHighlightingPositions = value; } }
    public int MoveEffectCount { get { return moveEffects.Count; } }

    // Set before spawning. The offline host owns both players, so IsOwner alone
    // can't tell the person on this device apart from the bot.
    public bool IsBot { get; set; }
    public bool IsLocalHuman { get { return IsOwner && !IsBot; } }
    #endregion

    #region Base Methods
    private void Awake()
    {
        UpdateBattleFigures += UpdateBattleFigure;

        
    }

    // Start is called before the first frame update
    void Start()
    {
        DontDestroyOnLoad(this);

        // Initialization
        if (OfflineMatch.IsActive) { playerID = IsBot ? OfflineMatch.BotPlayerID : OfflineMatch.HumanPlayerID; }
        else { playerID = (int)OwnerClientId; }
        playerTeam = "Player " + playerID;

        // Runs Delegates for both players
        Multiplayer_GameManager.EndCombatEvent += UpdateToCombatEnding;
        Figurine.OnApplyMoveEffect += ApplyMoveEffect;
        PlayerUI.OnEndTurn += EndingTurn;
        //MoveManager.OnUseExternalMove += CheckAutomaticExternalMoves;
        OnCompletedMoveEffect += ClearMoveEffect;
        Multiplayer_GameManager.OnCancelledMoveEffect += CancelMoveEffect;

        Debug.Log("Waiting for Scene to Change...");
        //NetworkManager.SceneManager.OnLoadEventCompleted += GamePreparation;
        Multiplayer_GameManager.OnChangeTurn += GamePreparation;
        Multiplayer_GameManager.OnChangeTurn += ClearSelectedFigurine;
        Multiplayer_GameManager.LoadPlayerTeams += LoadPlayerTeams;

        // Runs Delegates that only the owner of this player should run
        if (!IsOwner) { return; }

        
    }

    // Update is called once per frame
    void Update()
    {
        if (!IsLocalHuman) { return; }

        // Checks if player touches the screen or clicks the mouse. Only the start of a touch counts:
        // a UI button fires as the finger lifts, and a touch still counting on that frame would also
        // tap the board behind the button, cancelling the External Move it just started
        bool touchStarted = Input.touchCount > 0 && Input.GetTouch(0).phase == TouchPhase.Began;
        if ((Input.GetMouseButtonDown(0) || touchStarted) && canInteract && !SectionManager.IsInfirmaryAnimating)
        {
            PlayerInteract();
        }

    }
    #endregion

    #region Player Interaction
    private void PlayerInteract()
    {
        try
        {
            Ray ray = Camera.main.ScreenPointToRay(Input.mousePosition);
            RaycastHit hit;

            // Casts the ray and get the first game object hit
            Physics.Raycast(ray, out hit);

            if (hit.collider != null)
            {
                canInteract = false;
                string hitReferenceName = hit.collider.gameObject.name;
                PlayerInteractServerRpc(hitReferenceName);
            }
        }
        catch (Exception)
        {
        }
    }

    /// <summary>
    /// Occurs whenever the player interacts with the screen
    /// </summary>
    [ServerRpc]
    public void PlayerInteractServerRpc(string hitName, ServerRpcParams serverRpcParams = default)
    {
        // Every click gets an answer, even one that's ignored or fails: the player can't click
        // again until it arrives, so a missing answer would lock them out for the rest of the match
        try
        {
            HandleInteraction(hitName, serverRpcParams);
        }
        finally
        {
            AllowInteractionClientRpc(new ClientRpcParams
            {
                Send = new ClientRpcSendParams { TargetClientIds = new ulong[] { serverRpcParams.Receive.SenderClientId } }
            });
        }
    }

    [ClientRpc]
    private void AllowInteractionClientRpc(ClientRpcParams clientRpcParams = default)
    {
        canInteract = true;
    }

    private void HandleInteraction(string hitName, ServerRpcParams serverRpcParams)
    {
        // Checks if it's the clients turn
        ulong senderClientID = serverRpcParams.Receive.SenderClientId;
        GameObject hit = GameObject.Find(hitName);
        if (hit == null || SectionManager.IsInfirmaryAnimating)
        {
            return;
        }

        var clientRpcParams = new ClientRpcParams
        {
            Send = new ClientRpcSendParams
            {
                TargetClientIds = new ulong[] { senderClientID }
            }
        };

        // Checks if there is a current active move effect
        Multiplayer_GameManager.MoveEffectStateEnum currentMoveEffectState = Multiplayer_GameManager.Instance.MoveEffectState;
        if (currentMoveEffectState == Multiplayer_GameManager.MoveEffectStateEnum.PLAYERONE ||
            currentMoveEffectState == Multiplayer_GameManager.MoveEffectStateEnum.PLAYERTWO)
        {
            if (playerID == 1 && currentMoveEffectState == Multiplayer_GameManager.MoveEffectStateEnum.PLAYERONE)
            {
                CompleteMoveEffect(hit);
                OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams);
                return;
            }
            else if (playerID == 2 && currentMoveEffectState == Multiplayer_GameManager.MoveEffectStateEnum.PLAYERTWO)
            {
                CompleteMoveEffect(hit);
                OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams);
                return;
            }
            else
            {
                return;
            }
        }

        // Check if there is a current external move active
        if (activeExternalMove != "" && playerID == (int) Multiplayer_GameManager.Instance.GameBattleState)
        {
            CompleteExternalMove(hit);
            OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams);
            return;
        }

        // Checks if its the player's turn
        if (playerID == (int) Multiplayer_GameManager.Instance.GameBattleState)
        {
            if (DetectAttackFigure(hit, serverRpcParams)) { OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams); return; }
            if (DetectMoveFigure(hit, serverRpcParams))
            {
                OnEndTurn?.Invoke(this);
                OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams);
                return;
            }
        }

        if (DetectSelectFigure(hit, serverRpcParams)) { OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams); return; }
        OnPlayerInteractCompleteClientRpc(hit.name, clientRpcParams);
    }

    [ClientRpc]
    private void OnPlayerInteractCompleteClientRpc(string hitName, ClientRpcParams clientRpcParams = default)
    {
        GameObject hitObject = GameObject.Find(hitName);

        if (hitObject.tag == "Figurine")
        {
            selectedFigurine = hitObject.GetComponent<Figurine>();
        }
    }

    public bool DetectMoveFigure(GameObject hit, ServerRpcParams serverRpcParams)
    {
        if(hit == null || selectedFigurine == null)
        {
            return false;
        }

        if (hit.tag == "BoardSpace")
        {
            if (Multiplayer_GameManager.Instance.MovementTurns >= 1)
            {
                try
                {
                    if (selectedFigurine.Team != playerTeam || selectedFigurine.IsWaiting)
                    {
                        return false;
                    }
                }
                catch (Exception e) { }

                // Creates ClientRpcParams to identify which client to send the rpc to
                ClientRpcParams clientRpcParams = new ClientRpcParams
                {
                    Send = new ClientRpcSendParams { TargetClientIds = new ulong[] { serverRpcParams.Receive.SenderClientId } }
                };

                GameObject boardSpace = hit;
                Tile tile = boardSpace.GetComponent<Tile>();

                bool isPossibleSpace = false;
                if (selectedFigurine.PossiblePositions != null)
                {
                    foreach (List<Tile> tiles in selectedFigurine.PossiblePositions)
                    {
                        if (tiles.Contains(tile))
                        {
                            isPossibleSpace = true;
                        }
                    }
                }
                

                if (isPossibleSpace)
                {
                    StartCoroutine(StartMovingFigurine(clientRpcParams, tile));

                    
                    return true;
                }
                else
                {
                    return false;
                }
            }
            
        }

        return false;
    }

    [ClientRpc]
    private void UpdateFigurePositionClientRpc(string figureName, string newFigureSpaceName)
    {
        // This tells clients the destination early. MovementSequence still needs the
        // server's copy to hold the starting space, and the host shares that copy.
        if (IsHost) { return; }

        try
        {
            Figurine figurine = GameObject.Find(figureName).GetComponent<Figurine>();
            figurine.CurrentSpacePos = GameObject.Find(newFigureSpaceName);
        }
        catch (Exception)
        {
        }
        
    }
    [ClientRpc]
    private void StartedMovingFigureClientRpc(ClientRpcParams clientRpcParams)
    {
        // These events drive the local player's UI, so the bot's moves don't raise them
        if (IsLocalHuman) { OnFigureStartMoving?.Invoke(this); }

        AcknowledgeMovementServerRpc();
    }

    private IEnumerator StartMovingFigurine(ClientRpcParams clientRpcParams, Tile tile)
    {
        hasFigurineStartedMoving = false;
        bool hasFigurineStoppedMoving = false;
        MatchLog.Action(MatchLog.Board(), playerID, $"moves {MatchLog.ShortName(selectedFigurine)} to {tile.name}");
        Multiplayer_GameManager.Instance.MovementTurns--;

        // Handler for the OnStopMoving event
        Figurine.FigurineHandler handler = null;
        handler = (figure) =>
        {
            if (figure == selectedFigurine)
            {
                hasFigurineStoppedMoving = true;
                Figurine.OnStopMoving -= handler; 
            }
        };
        Figurine.OnStopMoving += handler;

        StartedMovingFigureClientRpc(clientRpcParams);
        UpdateFigurePositionClientRpc(selectedFigurine.name, tile.gameObject.name);

        yield return new WaitUntil(() => hasFigurineStartedMoving);

        hasFigurineStartedMoving = false;
        
        StartCoroutine(selectedFigurine.MovementSequence(tile));

        yield return new WaitUntil(() => hasFigurineStoppedMoving);

        // update state
        MovedFigureCallbackClientRpc(clientRpcParams);

    }

    [ServerRpc]
    private void AcknowledgeMovementServerRpc(ServerRpcParams rpcParams = default)
    {
        hasFigurineStartedMoving = true;
    }

    [ClientRpc]
    private void MovedFigureCallbackClientRpc(ClientRpcParams clientRpcParams)
    {
        // If the player can still attack, get the selected figures possible targets
        if (Multiplayer_GameManager.Instance.CanAttack)
        {
            selectedFigurine.GetPossibleTargets();
        }

        if (!IsLocalHuman) { return; }    // See StartedMovingFigureClientRpc

        OnFigureStopMoving.Invoke(this);
        OnFigureMoved?.Invoke(this);
    }

    /// <summary>
    /// Attacks with one of the bot's figures, through the same checks as a player's tap. Server only.
    /// </summary>
    public bool BotAttack(Figurine figure, Figurine target)
    {
        if (!IsServer || !IsBot || playerID != (int)Multiplayer_GameManager.Instance.GameBattleState ||
            !Multiplayer_GameManager.Instance.CanAttack || figure.Team != playerTeam || SectionManager.IsInfirmaryAnimating)
        {
            return false;
        }

        selectedFigurine = figure;
        return DetectAttackFigure(target.gameObject, default);
    }

    /// <summary>
    /// Uses one of the bot's External Moves, through the same checks as a player's taps:
    /// hitObject is the figure or tile it's used on (null for Heat Siphon). Server only.
    /// Returns whether the move was used.
    /// </summary>
    public bool BotUseExternalMove(Figurine figure, string moveName, GameObject hitObject)
    {
        if (!IsServer || !IsBot || playerID != (int)Multiplayer_GameManager.Instance.GameBattleState || figure.Team != playerTeam)
        {
            return false;
        }

        selectedFigurine = figure;
        if (!GetComponent<MoveManager>().BotUseExternalMove(moveName)) { return false; }

        // Heat Siphon completes by itself
        if (activeExternalMove != moveName) { return Multiplayer_GameManager.Instance.ExternalMoveUsedThisTurn; }

        CompleteExternalMove(hitObject);
        return Multiplayer_GameManager.Instance.ExternalMoveUsedThisTurn;
    }

    /// <summary>
    /// Picks the bot's tile for a move effect such as Pushback. Server only.
    /// </summary>
    public void BotCompleteMoveEffect(Tile tile)
    {
        if (!IsServer || !IsBot || SectionManager.IsInfirmaryAnimating) { return; }

        CompleteMoveEffect(tile.gameObject);
    }

    /// <summary>
    /// Moves one of the bot's figures, through the same checks as a player's tap. Server only.
    /// </summary>
    public bool BotMoveFigure(Figurine figure, Tile tile)
    {
        if (!IsServer || !IsBot || playerID != (int)Multiplayer_GameManager.Instance.GameBattleState ||
            SectionManager.IsInfirmaryAnimating)
        {
            return false;
        }

        if (figure.Team != playerTeam || figure.CurrentSpacePos.name.Contains("Infirmary"))
        {
            return false;
        }

        selectedFigurine = figure;
        figure.GetPossiblePositions();

        // The bot has no client of its own; the host stands in as the sender
        ServerRpcParams rpcParams = new ServerRpcParams
        {
            Receive = new ServerRpcReceiveParams { SenderClientId = NetworkManager.LocalClientId }
        };
        if (!DetectMoveFigure(tile.gameObject, rpcParams))
        {
            return false;
        }

        OnEndTurn?.Invoke(this);
        return true;
    }

    public bool DetectSelectFigure(GameObject hit, ServerRpcParams serverRpcParams)
    {
        // Detects if you click on one of your Figurines
        if (hit == null)
        {
            return false;
        }

        if (hit.tag == "Figurine")
        {
            selectedFigurine = hit.GetComponent<Figurine>();

            if (hit.GetComponent<Figurine>().Team == $"Player {playerID}")
            {
                IsHighlightingPositions = false;

                if (playerID == (int)Multiplayer_GameManager.Instance.GameBattleState &&
                    !selectedFigurine.CurrentSpacePos.name.Contains("Infirmary"))
                {
                    // Checks if the player can still move this turn
                    if (Multiplayer_GameManager.Instance.MovementTurns >= 1 && !selectedFigurine.IsWaiting)
                    {
                        IsHighlightingPositions = true;
                        selectedFigurine.GetPossiblePositions();
                        SetupBoard.Instance.FindAvailablePaths();
                    }

                    if (Multiplayer_GameManager.Instance.CanAttack)
                    {
                        selectedFigurine.GetPossibleTargets();
                        
                    }
                }

                // Creates ClientRpcParams to identify which client to send the rpc to
                ClientRpcParams clientRpcParams = new ClientRpcParams
                {
                    Send = new ClientRpcSendParams { TargetClientIds = new ulong[] { serverRpcParams.Receive.SenderClientId } }
                };

                SelectOwnFigurineClientRpc(selectedFigurine.gameObject, IsHighlightingPositions, clientRpcParams);
                return true;
            }
            else
            {
                // Creates ClientRpcParams to identify which client to send the rpc to
                ClientRpcParams clientRpcParams = new ClientRpcParams
                {
                    Send = new ClientRpcSendParams { TargetClientIds = new ulong[] { serverRpcParams.Receive.SenderClientId } }
                };

                SelectEnemyFigurineClientRpc(selectedFigurine.gameObject, clientRpcParams);
            }
            
        }

        return false;
    }

    [ClientRpc]
    private void SelectEnemyFigurineClientRpc(NetworkObjectReference figurineNetworkObject, ClientRpcParams clientRpcParams = default)
    {
        // Grabs the figurine from the object reference and sets the player's selected figurine to the proper figurine
        figurineNetworkObject.TryGet(out NetworkObject figurineObject);
        Figurine figurine = figurineObject.gameObject.GetComponent<Figurine>();
        selectedFigurine = figurine;

        // Invokes Select Figurine Callback
        SelectEnemyFigurine?.Invoke(this);
    }

    public bool DetectAttackFigure(GameObject hit, ServerRpcParams serverRpcParams)
    {
        if (hit == null)
        {
            return false;
        }
        // Detects if you clicked on a figurine
        if (hit.tag == "Figurine")
        {
            Figurine enemyFigure = hit.GetComponent<Figurine>();

            // Checks if the figure is an enemy
            if (enemyFigure.Team != $"Player {playerID}")
            {
                if (selectedFigurine == null)
                {
                    return false;
                }

                selectedFigurine.GetPossibleTargets();

                // Checks if it is a possible target to your selected figurine
                if (selectedFigurine.PossibleTargets.Contains(enemyFigure.gameObject))
                {
                    // Never from the bench or the infirmary, never by a figure that can't fight (the rock)
                    if (!selectedFigurine.CanStartFight)
                    {
                        return false;
                    }

                    // Starts Attack Sequence
                    Debug.Log("Starting Battle Attack Sequence");
                    MatchLog.Action(MatchLog.Board(), playerID, $"attacks {MatchLog.ShortName(enemyFigure)} with {MatchLog.ShortName(selectedFigurine)}");

                    // Sets both player's figures
                    Multiplayer_Player player1 = Multiplayer_GameManager.Instance.player1;
                    Multiplayer_Player player2 = Multiplayer_GameManager.Instance.player2;

                    if (playerID == 1)
                    {
                        player1.playerBattleFigure = selectedFigurine;
                        player1.enemyBattleFigure = enemyFigure;

                        player2.playerBattleFigure = enemyFigure;
                        player2.enemyBattleFigure = selectedFigurine;
                    }
                    else
                    {
                        player1.playerBattleFigure = enemyFigure;
                        player1.enemyBattleFigure = selectedFigurine;

                        player2.playerBattleFigure = selectedFigurine;
                        player2.enemyBattleFigure = enemyFigure;
                    }

                    OnBattleStart?.Invoke(this);
                    BattleStartClientRpc(playerBattleFigure.gameObject, enemyBattleFigure.gameObject, (ulong) playerID);
                    return true;
                }
            }
        }

        return false;
    }
    #endregion

    #region MoveEffects
    public void ApplyMoveEffect(Figurine sender, KeyValuePair<FigurineEffect.MoveEffects, int> moveEffect)
    {
        Debug.Log("Player Responding to ApplyMoveEffect Event!");
        // Only Apply Move Effect if the Figurine is part of the same team as the player
        if (sender.Team != playerTeam) { return; }

        // Add Move Effect
        Debug.Log("Applying Move Effect to Player!");
        moveEffects.Add(moveEffect.Key, moveEffect.Value);
    }

    public void CompleteMoveEffect(GameObject hitObject)
    {
        // A tap while the pushed figure is still moving would push it again
        if (isPushingBack) { return; }

        switch (Multiplayer_GameManager.Instance.activeMoveEffect)
        {
            case FigurineEffect.MoveEffects.Pushback:
                List<Tile>[] enemyPossiblePositions = enemyBattleFigure.GetPossiblePositions();
                if (enemyPossiblePositions == null)
                {
                    CompleteMoveEffectClientRpc();
                    OnCompletedMoveEffect?.Invoke(this);
                    return;
                }

                foreach (Tile possiblePosition in enemyPossiblePositions[0])
                {
                    if (hitObject == possiblePosition.gameObject)
                    {
                        Debug.Log("Completed Pushback Move Effect!");
                        StartCoroutine(PushbackCoroutine(possiblePosition));
                        break;
                    }
                }
                break;
            default:
                break;
        }
    }

    // Completes Pushback only once the figure has landed, so the turn doesn't pass mid-move
    private IEnumerator PushbackCoroutine(Tile tile)
    {
        isPushingBack = true;
        MatchLog.Note($"P{playerID} pushes {MatchLog.ShortName(enemyBattleFigure)} to {tile.name}");
        yield return StartCoroutine(enemyBattleFigure.MovementSequence(tile));
        isPushingBack = false;

        CompleteMoveEffectClientRpc();
        OnCompletedMoveEffect?.Invoke(this);
    }

    [ClientRpc]
    private void CompleteMoveEffectClientRpc()
    {
        if (IsHost) { return; }    // The server side already did this on the host

        OnCompletedMoveEffect?.Invoke(this);
        Multiplayer_GameManager.Instance.activeMoveEffect = FigurineEffect.MoveEffects.None;

    }

    public void NotifyMoveEffectCompleted()
    {
        OnCompletedMoveEffect?.Invoke(this);
    }

    private void ClearMoveEffect(Multiplayer_Player player)
    {
        // The server removes each effect from its own player's queue in
        // Multiplayer_GameManager.InitiatingMoveEffects; this only tidies the clients' copies
        if (IsServer) { return; }
        moveEffects.Remove(Multiplayer_GameManager.Instance.activeMoveEffect);
        Debug.Log("Move Effect Count : " + moveEffects.Count);
    }

    private void CancelMoveEffect()
    {
        CompleteMoveEffectClientRpc();
        OnCompletedMoveEffect?.Invoke(this);
    }

    #endregion

    #region External Moves
    public void CompleteExternalMove(GameObject hitObject)
    {
        bool externalMoveSuccessful = false;
        string boardBefore = MatchLog.Board();
        switch (activeExternalMove)
        {
            case "Fortification":
                externalMoveSuccessful = Fortification(hitObject);
                break;
            case "Fruitful Fury":
                externalMoveSuccessful = FruitfulFury(hitObject);
                break;
            case "Cleansing Rose":
                externalMoveSuccessful = CleansingRose(hitObject);
                break;
            case "Rejuvinate":
                externalMoveSuccessful = Rejuvinate(hitObject);
                break;
            case "Heat Siphon":
                externalMoveSuccessful = HeatSiphon();
                break;
            default:
                break;
        }

        if (externalMoveSuccessful == false)
        {
            activeExternalMove = "";
            OnCancelledExternalMove?.Invoke(this);
            CancelExternalMoveClientRpc();
            return;
        }

        MatchLog.Action(boardBefore, playerID, $"uses {activeExternalMove} with {MatchLog.ShortName(selectedFigurine)} on {MatchLog.ShortName(hitObject)}");

        string externalMoveAnnouncement = null;
        if (selectedFigurine != null)
        {
            externalMoveAnnouncement = $"{selectedFigurine.figurineName} used {activeExternalMove}";
            if (hitObject != null && hitObject.tag == "Figurine") { externalMoveAnnouncement += $" on {hitObject.GetComponent<Figurine>().figurineName}"; }
            ;
            externalMoveAnnouncement += "!";

            FigurineMove usedMove = Resources.Load<FigurineMove>($"Moves/{activeExternalMove}");
            Multiplayer_GameManager.Instance.SetMoveCooldownToMax(selectedFigurine, usedMove);
            Multiplayer_GameManager.Instance.MarkExternalMoveUsedThisTurn();
        }
        OnCompletedExternalMove?.Invoke(this);
        CompleteExternalMoveClientRpc(externalMoveAnnouncement);
        activeExternalMove = "";
    }

    public bool CheckAutomaticExternalMoves(string externalMoveName)
    {
        Debug.Log("Checking Automatic External Moves for : " + externalMoveName);
        Debug.Log("Current Active External Move : " + activeExternalMove);
        switch (externalMoveName)
        {
            case "Heat Siphon":
                CompleteExternalMove(null);
                return true;
                break;
            default:
                break;
        }

        return false;
    }



    #region External Move Functions
    private bool Fortification(GameObject hitObject)
    {
        if (hitObject.tag != "BoardSpace")
        {
            return false;
        }

        List<Tile>[] possibleSpawnLocations = selectedFigurine.GetPossiblePositions();
        foreach (Tile possibleSpawnLoc in possibleSpawnLocations[0])
        {
            GameObject rockWallPrefab = Resources.Load<GameObject>("Spawnables/Rock_Spawnable");
            if (hitObject == possibleSpawnLoc.gameObject)
            {
                Debug.Log("Completed Fortification External Move!");
                GameObject oldRockWall = GameObject.Find(selectedFigurine.Team + " - " + "Rock_Spawnable(Clone)");
                if (oldRockWall != null)
                {
                    // Despawn, not Destroy: a plain Destroy() only removes the
                    // server's own copy and never tells clients to remove
                    // theirs, leaving an orphaned rock on every client that's
                    // still subscribed to OnChangeTurn for decay ticking but
                    // whose server-side counterpart no longer exists.
                    NetworkObject oldRockNetworkObject = oldRockWall.GetComponent<NetworkObject>();
                    if (oldRockNetworkObject != null && oldRockNetworkObject.IsSpawned)
                    {
                        oldRockNetworkObject.Despawn();
                    }
                    else
                    {
                        Destroy(oldRockWall);
                    }
                }

                // Spawns in the Boulder Wall
                Vector3 spawnLoc = possibleSpawnLoc.transform.position + new Vector3(0, 5f, 0);

                GameObject prefabInstance = Instantiate(rockWallPrefab, spawnLoc, selectedFigurine.transform.rotation);
                Figurine wallFigurine = prefabInstance.GetComponent<Figurine>();
                // Captured before Spawn()/rename: NetworkObjectReference needs
                // Netcode's own spawn-registration bookkeeping to have settled
                // on the client before TryGet() can resolve it, which isn't
                // guaranteed in the same tick as the Spawn() call itself - it
                // silently failed on some clients, leaving their rock
                // permanently unrenamed and breaking later clicks on it. A
                // plain Instantiate()'d name only needs the GameObject to
                // exist, which is guaranteed the moment any RPC on it can run.
                string originalName = wallFigurine.name;
                wallFigurine.CurrentSpacePos = possibleSpawnLoc.gameObject;
                wallFigurine.Team = selectedFigurine.Team;
                NetworkObject wallNetworkObject = prefabInstance.GetComponent<NetworkObject>();
                wallNetworkObject.Spawn();
                wallFigurine.name = wallFigurine.Team + " - " + wallFigurine.name;
                wallFigurine.GainDebuff(FigurineEffect.StatusEffects.Decay, GameRules.RockDecayStacks);
                wallFigurine.CheckForSurroundKill();
                FortificationClientRpc(originalName, wallFigurine.name);
                return true;
            }
        }
        return false;
    }
    
    private bool FruitfulFury(GameObject hitObject)
    {
        if (hitObject.tag == "Figurine")
        {
            Figurine clickedFigurine = hitObject.GetComponent<Figurine>();
            // Objects such as the rock can't be healed, buffed or cleansed
            if (clickedFigurine.Team == $"Player {playerID}" && clickedFigurine.canReceiveEffects)
            {
                try
                {
                    if (clickedFigurine.CurrentSpacePos.name.Contains("Infirmary"))
                    {
                        return false;
                    }
                }
                catch (System.Exception) { }

                // Fruitfury Fury Effect
                if (selectedFigurine.buffs.ContainsKey(FigurineEffect.StatusEffects.Lifesteal))
                {
                    // Safe to use selectedFigurine.buffs[FigurineEffect.StatusEffects.Lifesteal]
                    int lifestealValue = selectedFigurine.buffs[FigurineEffect.StatusEffects.Lifesteal];
                    clickedFigurine.currentHealth += lifestealValue * selectedFigurine.attackStat;
                    if (clickedFigurine.currentHealth > clickedFigurine.totalHealth)
                    {
                        clickedFigurine.currentHealth = clickedFigurine.totalHealth;
                    }
                    clickedFigurine.TakeEffect();
                    selectedFigurine.buffs.Remove(FigurineEffect.StatusEffects.Lifesteal);
                    FruitfulFuryClientRpc(selectedFigurine.name, clickedFigurine.name);
                    return true;
                }
            }
        }
        return false;
    }
    
    private bool CleansingRose(GameObject hitObject)
    {
        if (hitObject.tag == "Figurine")
        {
            Figurine clickedFigurine = hitObject.GetComponent<Figurine>();
            // Objects such as the rock can't be healed, buffed or cleansed
            if (clickedFigurine.Team == $"Player {playerID}" && clickedFigurine.canReceiveEffects)
            {
                try
                {
                    Tile selectedFigurineTile = selectedFigurine.CurrentSpacePos.GetComponent<Tile>();
                    Tile clickedFigurineTile = clickedFigurine.CurrentSpacePos.GetComponent<Tile>();
                    // Check for Adjacent Unit
                    if (selectedFigurineTile.AccessibleTiles.Contains(clickedFigurineTile))
                    {
                        if (clickedFigurine.CurrentSpacePos.name.Contains("Infirmary"))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        return false;
                    }

                }
                catch (System.Exception) { return false; }

                // Cleansing Rose Effect
                if (clickedFigurine.debuffs.Count > 0)
                {
                    int randomDebuffIndex = UnityEngine.Random.Range(0, clickedFigurine.debuffs.Count);
                    FigurineEffect.StatusEffects randomDebuff = clickedFigurine.debuffs.ElementAt(randomDebuffIndex).Key;
                    clickedFigurine.debuffs.Remove(randomDebuff);
                    RemoveDebuffClientRpc(clickedFigurine.name, randomDebuff);
                    return true;
                }
            }    
        }
        return false;
    }

    private bool Rejuvinate(GameObject hitObject)
    {
        if (hitObject.tag == "Figurine")
        {
            Figurine clickedFigurine = hitObject.GetComponent<Figurine>();
            // Objects such as the rock can't be healed, buffed or cleansed
            if (clickedFigurine.Team == $"Player {playerID}" && clickedFigurine.canReceiveEffects) 
            {
                
                try
                {
                    Tile selectedFigurineTile = selectedFigurine.CurrentSpacePos.GetComponent<Tile>();
                    Tile clickedFigurineTile = clickedFigurine.CurrentSpacePos.GetComponent<Tile>();
                    // Check for Adjacent Unit
                    if (selectedFigurineTile.AccessibleTiles.Contains(clickedFigurineTile))
                    {
                        if (clickedFigurine.CurrentSpacePos.name.Contains("Infirmary"))
                        {
                            return false;
                        }
                    }
                    else
                    {
                        return false;
                    }
                    
                }
                catch (System.Exception) { return false;  }

                // Rejuvinate Effect
                FigurineEffect.StatusEffects statusEffect = FigurineEffect.StatusEffects.AttackUp;
                clickedFigurine.GainBuff(statusEffect, 2);
                clickedFigurine.TakeEffect();
                ApplyBuffClientRpc(clickedFigurine.name, statusEffect, 2);
                return true;
            }
        }
        return false;
    }

    private bool HeatSiphon()
    {
        Debug.Log("Heat Siphon Selected Figurine : " + selectedFigurine.name);
        // Grabs all the figurines on the board
        GameObject[] Figurines = GameObject.FindGameObjectsWithTag("Figurine");
        int totalBurnStacksRemoved = 0;
        foreach (GameObject figure in Figurines)
        {
            Figurine figurine = figure.GetComponent<Figurine>();
            // Check if the figurine has burn
            if (figurine.debuffs.ContainsKey(FigurineEffect.StatusEffects.Burn))
            {
                // Remove burn from the figurine
                int burnStacks = figurine.debuffs[FigurineEffect.StatusEffects.Burn];
                figurine.debuffs.Remove(FigurineEffect.StatusEffects.Burn);
                totalBurnStacksRemoved++;

                // Heal the selected figurine based on the number of burn stacks removed
                selectedFigurine.currentHealth += 3;
                if (selectedFigurine.currentHealth > selectedFigurine.totalHealth)
                    selectedFigurine.currentHealth = selectedFigurine.totalHealth;

            }
        }
        if (totalBurnStacksRemoved > 0)
        {
            selectedFigurine.incomingEffect.SelfBuffsToApply.Add(FigurineEffect.StatusEffects.AttackUp, totalBurnStacksRemoved);
        }
        selectedFigurine.TakeEffect();
        HeatSiphonClientRpc(selectedFigurine.name);
        return true;
    }
    #endregion
    #endregion

    #region Update Status Effect Client Rpcs
    [ClientRpc]
    private void ApplyBuffClientRpc(string clickedFigurineName, FigurineEffect.StatusEffects statusEffect, int stacks)
    {
        Figurine clickedFigurine = GameObject.Find(clickedFigurineName).GetComponent<Figurine>();

        // The host shares the server's copy, which already has the buff
        if (!IsHost)
        {
            clickedFigurine.buffs[statusEffect] = clickedFigurine.buffs.GetValueOrDefault(statusEffect) + stacks;
            clickedFigurine.TakeEffect();
        }

        // Currently only used by Rejuvinate; if this RPC gets reused by a
        // non-heal move later, move this to a dedicated RPC instead.
        OnHealEffectTriggered?.Invoke(clickedFigurine);
    }

    [ClientRpc]
    private void ApplyDebuffClientRpc(string clickedFigurineName, FigurineEffect.StatusEffects statusEffect, int stacks)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        Figurine clickedFigurine = GameObject.Find(clickedFigurineName).GetComponent<Figurine>();
        clickedFigurine.debuffs[statusEffect] = clickedFigurine.debuffs.GetValueOrDefault(statusEffect) + stacks;
        clickedFigurine.TakeEffect();
    }

    [ClientRpc]
    private void RemoveDebuffClientRpc(string clickedFigurineName, FigurineEffect.StatusEffects statusEffect)
    {
        Figurine clickedFigurine = GameObject.Find(clickedFigurineName).GetComponent<Figurine>();

        // The host shares the server's copy, which already had it removed
        if (!IsHost)
        {
            clickedFigurine.debuffs.Remove(statusEffect);
            clickedFigurine.TakeEffect();
        }

        // Currently only used by Cleansing Rose; if this RPC gets reused by a
        // non-heal move later, move this to a dedicated RPC instead.
        OnHealEffectTriggered?.Invoke(clickedFigurine);
    }

    [ClientRpc]
    private void RemoveBuffClientRpc(string clickedFigurineName, FigurineEffect.StatusEffects statusEffect)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        Figurine clickedFigurine = GameObject.Find(clickedFigurineName).GetComponent<Figurine>();
        clickedFigurine.buffs.Remove(statusEffect);
        clickedFigurine.TakeEffect();
    }
    #endregion

    #region External Move Client Rpc
    [ClientRpc]
    private void FortificationClientRpc(string originalRockName, string newRockName)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        // Name-based, not NetworkObjectReference: this runs in the same tick
        // as the Spawn() call, and TryGet() depends on Netcode's own
        // spawn-registration bookkeeping having settled on the client by
        // then, which isn't guaranteed. A plain GameObject.Find only needs
        // the GameObject to exist, which Instantiate() already guarantees
        // before any RPC on it can run. Safe now that the old rock is
        // properly Despawn()'d in Fortification() rather than Destroy()'d,
        // so there's never more than one unrenamed rock to collide with.
        GameObject rockWallGO = GameObject.Find(originalRockName);
        if (rockWallGO == null) { return; }

        rockWallGO.name = newRockName;
        Figurine wallFigurine = rockWallGO.GetComponent<Figurine>();
        // GetValueOrDefault + assignment instead of Add: tolerates being
        // called twice on the same figurine without throwing.
        wallFigurine.debuffs[FigurineEffect.StatusEffects.Decay] = wallFigurine.debuffs.GetValueOrDefault(FigurineEffect.StatusEffects.Decay) + GameRules.RockDecayStacks;
    }

    [ClientRpc]
    private void FruitfulFuryClientRpc(string selectedFigureName, string clickedFigurineName)
    {
        Figurine clickedFigurine = GameObject.Find(clickedFigurineName).GetComponent<Figurine>();

        // The host shares the server's copy: it's already healed, and Lifesteal is gone
        if (!IsHost)
        {
            Figurine externalMoveSelectedFigurine = GameObject.Find(selectedFigureName).GetComponent<Figurine>();
            int lifestealValue = externalMoveSelectedFigurine.buffs[FigurineEffect.StatusEffects.Lifesteal];
            clickedFigurine.currentHealth += lifestealValue * externalMoveSelectedFigurine.attackStat;
            if (clickedFigurine.currentHealth > clickedFigurine.totalHealth)
            {
                clickedFigurine.currentHealth = clickedFigurine.totalHealth;
            }
            clickedFigurine.TakeEffect();
            externalMoveSelectedFigurine.buffs.Remove(FigurineEffect.StatusEffects.Lifesteal);
        }
        OnHealEffectTriggered?.Invoke(clickedFigurine);
    }

    [ClientRpc]
    private void HeatSiphonClientRpc(string selectedFigureName)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        Figurine selectedFigurine = GameObject.Find(selectedFigureName).GetComponent<Figurine>();

        // Grabs all the figurines on the board
        GameObject[] Figurines = GameObject.FindGameObjectsWithTag("Figurine");
        int totalBurnStacksRemoved = 0;
        foreach (GameObject figure in Figurines)
        {
            Figurine figurine = figure.GetComponent<Figurine>();
            // Check if the figurine has burn
            if (figurine.debuffs.ContainsKey(FigurineEffect.StatusEffects.Burn))
            {
                // Remove burn from the figurine
                int burnStacks = figurine.debuffs[FigurineEffect.StatusEffects.Burn];
                figurine.debuffs.Remove(FigurineEffect.StatusEffects.Burn);
                totalBurnStacksRemoved++;

                // Heal the selected figurine based on the number of burn stacks removed
                selectedFigurine.currentHealth += 3;
                if (selectedFigurine.currentHealth > selectedFigurine.totalHealth)
                    selectedFigurine.currentHealth = selectedFigurine.totalHealth;

            }
        }
        if (totalBurnStacksRemoved > 0)
        {
            selectedFigurine.incomingEffect.SelfBuffsToApply.Add(FigurineEffect.StatusEffects.AttackUp, totalBurnStacksRemoved);
        }
        selectedFigurine.TakeEffect();
    }

    [ClientRpc]
    private void CompleteExternalMoveClientRpc(string externalMoveAnnouncement)
    {
        activeExternalMove = "";
        if (!IsHost) { OnCompletedExternalMove?.Invoke(this); }    // CompleteExternalMove raised it on the host
        ExternalMoveAnnouncement?.Invoke(externalMoveAnnouncement);
    }

    [ClientRpc]
    private void CancelExternalMoveClientRpc()
    {
        activeExternalMove = "";
        if (!IsHost) { OnCancelledExternalMove?.Invoke(this); }    // CompleteExternalMove raised it on the host
    }
    #endregion

    [ClientRpc]
    public void BattleStartClientRpc(NetworkObjectReference attackerFigurine,NetworkObjectReference enemyFigurine, ulong attackerID)
    {
        Debug.Log("Invoking Battle Start Client Rpc");

        attackerFigurine.TryGet(out NetworkObject attackerNetworkObject);
        Figurine attackerFigure = attackerNetworkObject.gameObject.GetComponent<Figurine>();

        enemyFigurine.TryGet(out NetworkObject enemyNetworkObject);
        Figurine enemyFigure = enemyNetworkObject.gameObject.GetComponent<Figurine>();

        // On the host, DetectAttackFigure already set the battle figures and raised
        // OnBattleStart. Skipping this also keeps a figure that can't fight from
        // getting the Empty Move here, which the online server never does either.
        if (IsHost) { return; }

        UpdateBattleFigures(attackerFigure, enemyFigure, attackerID);

        Debug.Log($"BattleStartClientRpc called on client {NetworkManager.Singleton.LocalClientId}, OwnerClientId: {OwnerClientId}");
        OnBattleStart?.Invoke(this);

    }

    #region Manage Figurine Memory
    private void UpdateBattleFigure(Figurine attackerFigurine, Figurine enemyFigurine, ulong attackerID)
    {
        Debug.Log("Attacker ID : " + attackerID);
        Debug.Log("Player ID : " + playerID);

        // You are attacking
        if (attackerID == (ulong) playerID)
        {
            playerBattleFigure = attackerFigurine;
            enemyBattleFigure = enemyFigurine;
        }
        // You are not the attacker
        else
        {
            playerBattleFigure = enemyFigurine;
            enemyBattleFigure = attackerFigurine;
        }

        if (playerBattleFigure.isAbleToFight == false)
        {
            combatMove = Resources.Load<FigurineMove>("Moves/Empty Move");
        }
    }

    private void ClearSelectedFigurine(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        selectedFigurine = null;
    }
    #endregion

    [ClientRpc]
    private void SelectOwnFigurineClientRpc(NetworkObjectReference figurineNetworkObject, bool IsHighlightingPositions, ClientRpcParams clientRpcParams = default)
    {
        Debug.Log("Selected Own Figurine Client Rpc");

        // Grabs the figurine from the object reference and sets the player's selected figurine to the proper figurine
        figurineNetworkObject.TryGet(out NetworkObject figurineObject);
        Figurine figurine = figurineObject.gameObject.GetComponent<Figurine>();
        selectedFigurine = figurine;
        this.IsHighlightingPositions = IsHighlightingPositions;

        IsHighlightingPositions = false;

        // Invokes Select Figurine Callback
        SelectOwnFigurine?.Invoke(this);

        // Checks if the player can still move this turn
        if (Multiplayer_GameManager.Instance.MovementTurns >= 1)
        {
            IsHighlightingPositions = true;
            selectedFigurine.GetPossiblePositions();
            SetupBoard.Instance.FindAvailablePaths();
        }

        if (Multiplayer_GameManager.Instance.CanAttack)
        {
            selectedFigurine.GetPossibleTargets();
            FindingPossibleTargets?.Invoke(this);
        }

    }

    #region Player Teams
    private void LoadPlayerTeams()
    {
        Debug.Log("Loading Player Teams after event was invoked!");
        if (IsBot)
        {
            SendPlayerTeamToServerRpc(JsonUtility.ToJson(new PlayerTeamData { figureNames = OfflineMatch.BotTeam }));
            return;
        }

        string savedTeamString = File.ReadAllText(Application.persistentDataPath + "/savedTeam.txt");

        if (IsOwner)
        {
            SendPlayerTeamToServerRpc(savedTeamString);
        }
    }

    [ServerRpc]
    public void SendPlayerTeamToServerRpc(string savedTeamString, ServerRpcParams serverRpcParams = default)
    {
        Debug.Log("Loading Player Team Data!");
        PlayerTeamData playerTeamData = JsonUtility.FromJson<PlayerTeamData>(savedTeamString);
        for (int i = 0; i < playerTeamData.figureNames.Length; i++)
        {
            playerTeamPrefabs[i] = Resources.Load<GameObject>($"Figurines/{playerTeamData.figureNames[i]}");
        }
        OnPartyLoaded?.Invoke(this);

        UpdatePlayerTeamClientRpc(savedTeamString);
    }

    [ClientRpc]
    private void UpdatePlayerTeamClientRpc(string savedTeamString)
    {
        PlayerTeamData playerTeamData = JsonUtility.FromJson<PlayerTeamData>(savedTeamString);
        for (int i = 0;i < playerTeamData.figureNames.Length;i++)
        {
            playerTeamPrefabs[i] = Resources.Load<GameObject>($"Figurines/{playerTeamData.figureNames[i]}");
        }
    }
    #endregion

    #region Game Preparation
    /// <summary>
    /// Runs whenever the Multiplayer Battle Scene gets completely loaded in.
    /// Runs for only the clients player
    /// </summary>
    /// <param name="sceneEvent"></param>
    public void SceneLoaded(SceneEvent sceneEvent)
    {
        Debug.Log("Scene Loaded! : " + sceneEvent.ToString());
        if (sceneEvent.SceneEventType == SceneEventType.LoadEventCompleted)
        {
            PlayerSceneLoad.Invoke(this);
        }

    }

    /// <summary>
    /// Runs whenever the Multiplayer Battle Scene gets loaded in.
    /// Runs for the both player objects
    /// </summary>
    /// <param name="sceneEvent"></param>
    public void GamePreparation(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        GamePreparation();
    }

    public void GamePreparation()
    {
        Debug.Log("Preparing Game!");
        Multiplayer_GameManager.OnChangeTurn -= GamePreparation;

        if (playerID == 1)
        {
            Multiplayer_GameManager.Instance.player1 = this;
        }
        else if (playerID == 2)
        {
            Multiplayer_GameManager.Instance.player2 = this;
        }

        if (!IsOwner) { return; }

        PrepareGame?.Invoke(this);
    }

    public void LoadPlayerTeam()
    {
        if (File.Exists(Application.persistentDataPath + "/savedTeam.txt"))
        {
            string saveString = File.ReadAllText(Application.persistentDataPath + "/savedTeam.txt");

            PlayerTeamData playerTeamData = JsonUtility.FromJson<PlayerTeamData>(saveString);
            for (int i = 0; i < playerTeamData.figureNames.Length; i++)
            {
                Debug.Log("Figurine Name : " + playerTeamData.figureNames[i]);
                playerTeamPrefabs[i] = Resources.Load<GameObject>("Figurines/" + playerTeamData.figureNames[i]);
            }
        }
    }
    #endregion

    public void StartTurn(Multiplayer_GameManager gameManager)
    {
        TurnStart(this);
    }

    private void UpdateToCombatEnding()
    {
        combatMove = null;
    }

    private void EndingTurn()
    {
        activeExternalMove = "";
    }

    private class PlayerTeamData
    {
        public string[] figureNames;
    }
}
