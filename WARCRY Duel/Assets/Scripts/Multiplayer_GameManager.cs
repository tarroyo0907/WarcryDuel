using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;

using static FigurineEffect;


public class Multiplayer_GameManager : NetworkBehaviour
{
    #region Delegates
    public delegate void GameManagerHandler();
    public delegate void ChangeTurnHandler(MultiplayerBattleState previousState, MultiplayerBattleState newState);
    public delegate void CombatTurnHandler(FigureCombatEnum previousState, FigureCombatEnum newState);
    public delegate void MoveEffectHandler(FigurineEffect.MoveEffects moveEffect);
    #endregion

    #region Events
    public static event GameManagerHandler OnGameStart;
    public static event ChangeTurnHandler OnChangeTurn;
    public static event GameManagerHandler EndGameEvent;

    public static event GameManagerHandler OnCombatStart;
    public static event CombatTurnHandler OnChangeCombatTurn;
    public static event GameManagerHandler InitiateMoves;
    public static event GameManagerHandler EndCombatEvent;
    // Growing Flames' splash has landed. It comes after EndCombatEvent has already sent the fight's
    // knockouts to the infirmary, so its own need sending too, or they stay in play at 0 HP.
    public static event GameManagerHandler SplashDamageEvent;
    public static event GameManagerHandler OnCancelledMoveEffect;
    public static event GameManagerHandler LoadPlayerTeams;

    public static event MoveEffectHandler OnInitiateMoveEffect;
    #endregion

    #region Fields
    public enum MultiplayerBattleState { START, PLAYERONETURN, PLAYERTWOTURN, GAMEOVER };
    public MultiplayerBattleState GameBattleState = MultiplayerBattleState.START;
    public string gameWinner = null;

    public enum FigureCombatEnum { START, CLASH, END }
    public FigureCombatEnum FigureCombatState = FigureCombatEnum.START;

    public enum MoveEffectStateEnum { INACTIVE, PLAYERONE, PLAYERTWO}
    public MoveEffectStateEnum MoveEffectState = MoveEffectStateEnum.INACTIVE;

    public static Multiplayer_GameManager Instance = null;

    [Header("\nGameplay Fields")]
    [SerializeField] private int movementTurns = 1;
    [SerializeField] private bool canAttack = true;
    [SerializeField] private bool externalMoveUsedThisTurn = false;
    [SerializeField] private int combatMovesCompleted = 0;
    [SerializeField] private GameObject BattleObjectLoc1;
    [SerializeField] private GameObject BattleObjectLoc2;
    public int currentTurn = 0;

    [SerializeField] private int playerDamage = 0;
    [SerializeField] private int enemyDamage = 0;

    public FigurineEffect.MoveEffects activeMoveEffect;
    public bool waitingForCompletedMoveEffect = false;

    // Player References
    [SerializeField] public Multiplayer_Player player1;
    [SerializeField] public Multiplayer_Player player2;

    private int playerTeamsLoaded = 0;
    #endregion

    #region Properties
    public int MovementTurns { get { return movementTurns; } set { movementTurns = value; } }
    public bool CanAttack { get { return canAttack; } set { canAttack = value; } }
    public bool ExternalMoveUsedThisTurn { get { return externalMoveUsedThisTurn; } }
    #endregion

    #region Base Methods
    // Methods
    private void Awake()
    {
        Instance = this;

        NetworkManager.SceneManager.OnLoadComplete += SceneLoaded;

        // Not in Start(): an offline host has no other clients to wait for, so this
        // event can fire before any Start() in the scene has run.
        if (NetworkManager.Singleton.IsServer)
        {
            NetworkManager.SceneManager.OnLoadEventCompleted += StartGame;
        }
    }

    // Start is called before the first frame update
    async void Start()
    {
        if (IsServer)
        {
            Debug.Log("Subcribing Events in GameManager as Server!");
            PlayerUI.OnEndTurn += ChangeTurn;
            Multiplayer_Player.OnBattleStart += StartCombat;
            BattleUI.OnBattleMoveChosen += CombatClash;
            MoveManager.OnMoveEnd += EndCombat;
            Multiplayer_Player.OnCompletedMoveEffect += CompletedMoveEffect;
            Figurine.OnStopMoving += CheckForWin;
            Multiplayer_Player.OnPartyLoaded += OnPlayerPartyLoaded;

            // Grabs both players if they are connected
            Debug.Log("Connected Clients Count: " + NetworkManager.Singleton.ConnectedClients.Count);
            for (int i=0; i < NetworkManager.Singleton.ConnectedClients.Count; i++)
            {
                Debug.Log("Client ID: " + NetworkManager.Singleton.ConnectedClientsIds[i]);
            }
            if (NetworkManager.Singleton.ConnectedClients.Count >= 2)
            {
                player1 = NetworkManager.Singleton.ConnectedClients[1].PlayerObject.GetComponent<Multiplayer_Player>();
                player2 = NetworkManager.Singleton.ConnectedClients[2].PlayerObject.GetComponent<Multiplayer_Player>();
            }
            else if (OfflineMatch.IsActive)
            {
                foreach (Multiplayer_Player player in FindObjectsByType<Multiplayer_Player>(FindObjectsSortMode.None))
                {
                    if (player.IsBot) { player2 = player; }
                    else { player1 = player; }
                }
            }

        }
    }

    // Update is called once per frame
    void Update()
    {

    }
    #endregion

    #region GameStates

    void SceneLoaded(ulong clientId, string sceneName, LoadSceneMode loadSceneMode)
    {
        Debug.Log("Scene Successfully Loaded!");
    }

    void StartGame(string sceneName, LoadSceneMode loadSceneMode, List<ulong> clientsCompleted, List<ulong> clientsTimedOut)
    {
        Debug.Log("Running Start Game Coroutine!");
        StartCoroutine(StartGameCoroutine());
    }

    IEnumerator StartGameCoroutine()
    {
        // Lets every Start() in the scene finish subscribing first (see Awake)
        yield return null;
        yield return null;

        Debug.Log("Invoking Player Team Loading!");
        LoadPlayerTeamClientRpc();

        yield return new WaitUntil(() => playerTeamsLoaded == 2);

        Debug.Log("Starting Game! Setting state to Player One's Turn!");
        GameBattleState = MultiplayerBattleState.PLAYERONETURN;
        UpdateGameStateClientRpc(MultiplayerBattleState.START, MultiplayerBattleState.PLAYERONETURN);
        currentTurn++;

        Debug.Log("Invoking Game Start Event!");
        OnGameStart?.Invoke();
    }

    [ClientRpc]
    private void LoadPlayerTeamClientRpc()
    {
        LoadPlayerTeams?.Invoke();
    }


    [ClientRpc]
    private void UpdateGameStateClientRpc(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        Debug.Log("Changing Game State!");
        GameBattleState = newState;
        Debug.Log("Game Battle State : " + GameBattleState);
        if (!IsHost) { currentTurn++; }    // The server side already counted this turn
        externalMoveUsedThisTurn = false;
        OnChangeTurn?.Invoke(previousState, newState);
    }

    private void OnPlayerPartyLoaded(Multiplayer_Player player)
    {
        Debug.Log("A party has been loaded! Counter increased! " + playerTeamsLoaded);
        playerTeamsLoaded++;
    }

    public void ChangeTurn()
    {
        if (IsServer)
        {
            MultiplayerBattleState previousState = GameBattleState;
            MatchLog.Note($"turn {currentTurn} ends");
            switch (GameBattleState)
            {
                case (MultiplayerBattleState.PLAYERONETURN):
                    GameBattleState = MultiplayerBattleState.PLAYERTWOTURN;
                    break;

                case (MultiplayerBattleState.PLAYERTWOTURN):
                    GameBattleState = MultiplayerBattleState.PLAYERONETURN;
                    break;

                default:
                    break;
            }
            movementTurns = 1;
            canAttack = true;
            externalMoveUsedThisTurn = false;
            activeMoveEffect = FigurineEffect.MoveEffects.None;
            MoveEffectState = MoveEffectStateEnum.INACTIVE;
            player1.selectedFigurine = null;
            player2.selectedFigurine = null;
            currentTurn++;

            UpdateMoveCooldowns(GameBattleState);

            // Updates Clients Gamestate
            UpdateGameStateClientRpc(previousState, GameBattleState);


        }

    }

    private void CheckForWin(Figurine figure)
    {
        if (IsServer)
        {
            // If player 2's figurine lands on Player 1's Goal Space.
            if (figure.CurrentSpacePos.name == "PlayerOneGoalSpace" &&
                figure.Team == "Player 2")
            {
                Debug.Log("Player 2 is the Winner!");
                gameWinner = "Player 2";
            }
            // If Player 1's figurine lands on Player 2's Goal Space.
            else if (figure.CurrentSpacePos.name == "PlayerTwoGoalSpace" &&
                figure.Team == "Player 1")
            {
                Debug.Log("Player 1 is the Winner!");
                gameWinner = "Player 1";
            }
            // If there is no winner yet,
            else
            {
                // Return from function.
                Debug.Log("No Winner Yet");
                return;
            }

            // End the game
            Debug.Log("Ending the Game!");
            MatchLog.Note($"{gameWinner} wins");
            MultiplayerBattleState previousState = GameBattleState;
            GameBattleState = MultiplayerBattleState.GAMEOVER;
            UpdateGameStateClientRpc(previousState, GameBattleState);

            EndGameClientRpc(gameWinner);
        }
    }

    [ClientRpc]
    private void EndGameClientRpc(string Winner)
    {
        Debug.Log("Ending Game on Client");

        // Updates the Game Winner
        gameWinner = Winner;

        // Invokes the End Game Event
        EndGameEvent?.Invoke();
    }

    private void UpdateMoveCooldowns(MultiplayerBattleState newState)
    {
        // Ensures that the function is only running on the server
        if (IsServer)
        {
            // Compiles a list of the figurines who are owned by the player whose turn it is
            List<Figurine> figurineList = new List<Figurine>();
            List<NetworkObjectReference> objectReferenceList = new List<NetworkObjectReference>();

            // Adds the figurines depending on the turn
            if (newState == MultiplayerBattleState.PLAYERONETURN) { objectReferenceList.AddRange(player1.PlayerTeamUnits); }
            if (newState == MultiplayerBattleState.PLAYERTWOTURN) { objectReferenceList.AddRange(player2.PlayerTeamUnits); }

            foreach (NetworkObjectReference objectReference in objectReferenceList)
            {
                objectReference.TryGet(out NetworkObject figurineNetworkObject);
                Figurine currentFigurine = figurineNetworkObject.gameObject.GetComponent<Figurine>();
                figurineList.Add(currentFigurine);
            }

            // Decrease the move cooldown for each move of every figurine
            foreach (Figurine figurine in figurineList)
            {
                // Creates a temp list of the figurines moves
                List<FigurineMove> figurineMovesList = new List<FigurineMove>();
                figurineMovesList.Add(figurine.move1);
                figurineMovesList.Add(figurine.move2);
                figurineMovesList.Add(figurine.move3);

                // Iterates through each move
                foreach (FigurineMove move in figurineMovesList)
                {
                    // Reduces the move cooldown by 1
                    figurine.moveCooldowns[move]--;

                    // Prevents the move cooldown from going below 0
                    if (figurine.moveCooldowns[move] <= 0)
                    {
                        figurine.moveCooldowns[move] = 0;
                    }

                    // Sends a ClientRPC to update the value on the client's side
                    UpdateMoveCooldownsClientRpc(figurine.gameObject, move.moveName, figurine.moveCooldowns[move]);
                }
            }
        }
    }

    [ClientRpc]
    private void UpdateMoveCooldownsClientRpc(NetworkObjectReference networkObject, string moveName, int moveCooldownValue)
    {
        // Grabs the Figurine Component from the Network Object Reference
        networkObject.TryGet(out NetworkObject figurineNetworkObject);
        Figurine figurine = figurineNetworkObject.gameObject.GetComponent<Figurine>();

        // Grab the Move using the specified name
        FigurineMove figurineMove = Resources.Load<FigurineMove>($"Moves/{moveName}");

        // Update the move cooldown
        figurine.moveCooldowns[figurineMove] = moveCooldownValue;
    }

    // Sets a single move's cooldown to its max value (e.g. right after an External Move resolves)
    // and syncs that value to clients, mirroring UpdateMoveCooldowns/UpdateMoveCooldownsClientRpc above.
    public void SetMoveCooldownToMax(Figurine figurine, FigurineMove move)
    {
        if (!IsServer) { return; }

        figurine.moveCooldowns[move] = move.moveCooldown;
        SetMoveCooldownClientRpc(figurine.gameObject, move.moveName, move.moveCooldown);
    }

    [ClientRpc]
    private void SetMoveCooldownClientRpc(NetworkObjectReference networkObject, string moveName, int moveCooldownValue)
    {
        networkObject.TryGet(out NetworkObject figurineNetworkObject);
        Figurine figurine = figurineNetworkObject.gameObject.GetComponent<Figurine>();

        FigurineMove figurineMove = Resources.Load<FigurineMove>($"Moves/{moveName}");

        figurine.moveCooldowns[figurineMove] = moveCooldownValue;
    }

    // Marks that this turn's one allowed External Move has been used, and
    // syncs that to clients so the UI can hide the option for the rest of
    // the turn. Reset back to false in ChangeTurn()/UpdateGameStateClientRpc.
    public void MarkExternalMoveUsedThisTurn()
    {
        if (!IsServer) { return; }

        externalMoveUsedThisTurn = true;
        MarkExternalMoveUsedThisTurnClientRpc();
    }

    [ClientRpc]
    private void MarkExternalMoveUsedThisTurnClientRpc()
    {
        externalMoveUsedThisTurn = true;
    }

    #endregion

    #region CombatSystem
    private void StartCombat(Multiplayer_Player player)
    {
        // Sets the combat state to the state that matches the player's ID
        FigureCombatState = (FigureCombatEnum)player.playerID;

        // Leaves a stand-in behind on the board before the real figures
        // teleport away to fight, on this process and every client's.
        SpawnBattleStandIns(player.playerBattleFigure, player.enemyBattleFigure);
        SpawnBattleStandInsClientRpc(player.playerBattleFigure.gameObject, player.enemyBattleFigure.gameObject);

        // Moves Figures to their Battle Locations depending on their client ID
        if (player.playerID == 1)
        {
            player.playerBattleFigure.transform.position = BattleObjectLoc1.transform.position;
            player.playerBattleFigure.transform.rotation = BattleObjectLoc1.transform.rotation;

            player.enemyBattleFigure.transform.position = BattleObjectLoc2.transform.position;
            player.enemyBattleFigure.transform.rotation = BattleObjectLoc2.transform.rotation;
        }
        else if (player.playerID == 2)
        {
            player.playerBattleFigure.transform.position = BattleObjectLoc2.transform.position;
            player.playerBattleFigure.transform.rotation = BattleObjectLoc2.transform.rotation;

            player.enemyBattleFigure.transform.position = BattleObjectLoc1.transform.position;
            player.enemyBattleFigure.transform.rotation = BattleObjectLoc1.transform.rotation;
        }

        OnCombatStart?.Invoke();
        UpdateCombatStateClientRpc(FigureCombatEnum.START, FigureCombatState);
    }


    [ClientRpc]
    private void UpdateCombatStateClientRpc(FigureCombatEnum previousState, FigureCombatEnum newState)
    {
        FigureCombatState = newState;
        OnChangeCombatTurn?.Invoke(previousState, newState);
        activeMoveEffect = FigurineEffect.MoveEffects.None;
        MoveEffectState = MoveEffectStateEnum.INACTIVE;
    }

    private void CombatClash()
    {
        // Checks if both players have moves selected
        if (player1.combatMove != null &&
            player2.combatMove != null)
        {
            // Start Clash
            InitiateMoves?.Invoke();
            CombatClashClientRpc();
        }
    }

    [ClientRpc]
    private void CombatClashClientRpc()
    {
        if (IsHost) { return; }    // The server side already did this on the host

        Debug.Log("Initiating Moves");
        InitiateMoves?.Invoke();
    }

    private void EndCombat()
    {
        Debug.Log("Checking for End Combat");
        // Each time a move is completed, increments this value
        combatMovesCompleted++;

        // Once both moves are completed, ends combat
        if (combatMovesCompleted == 2)
        {
            // Starts the End Combat Coroutine
            combatMovesCompleted = 0;
            StartCoroutine(EndCombatCoroutine());
        }
    }

    // Where each fighter stood when the fight ended, before a knockout sends it to the
    // infirmary: Growing Flames splashes around the target's tile even if the hit knocked it out
    private readonly Dictionary<Figurine, Tile> fightTiles = new Dictionary<Figurine, Tile>();

    private IEnumerator EndCombatCoroutine()
    {
        // Waits a bit before ending the combat
        yield return new WaitForSeconds(2.5f);

        // Removes the board stand-ins now that the real figures are coming back
        DespawnBattleStandIn(player1.playerBattleFigure);
        DespawnBattleStandIn(player1.enemyBattleFigure);
        DespawnBattleStandInsClientRpc(player1.playerBattleFigure.gameObject, player1.enemyBattleFigure.gameObject);

        // Moves Combat Figurines back to their original positions
        player1.playerBattleFigure.transform.position = player1.playerBattleFigure.CurrentSpacePos.transform.position;
        player1.playerBattleFigure.ReturnToOriginalAlignment();

        player1.enemyBattleFigure.transform.position = player1.enemyBattleFigure.CurrentSpacePos.transform.position;
        player1.enemyBattleFigure.ReturnToOriginalAlignment();

        fightTiles.Clear();
        fightTiles[player1.playerBattleFigure] = player1.playerBattleFigure.CurrentSpacePos.GetComponent<Tile>();
        fightTiles[player1.enemyBattleFigure] = player1.enemyBattleFigure.CurrentSpacePos.GetComponent<Tile>();

        // Invokes the End Combat Event
        EndCombatEvent?.Invoke();

        Multiplayer_Player attacker = null;
        Multiplayer_Player defender = null;
        if (GameBattleState == MultiplayerBattleState.PLAYERONETURN) { attacker = player1; defender = player2; }
        else if (GameBattleState == MultiplayerBattleState.PLAYERTWOTURN) { attacker = player2; defender = player1; }

        if (attacker.moveEffects.Count > 0 || defender.moveEffects.Count > 0)
        {
            StartCoroutine(InitiatingMoveEffects(attacker, defender));
        }
        else
        {
            ChangeTurn();
        }

        EndCombatClientRpc();
    }

    [ClientRpc]
    private void EndCombatClientRpc()
    {
        if (IsHost) { return; }    // The server side already did this on the host

        // Invokes the End Combat Event
        EndCombatEvent?.Invoke();
    }

    #region Battle Stand-Ins
    // While a figure is away fighting at BattleObjectLoc1/2, this leaves a
    // cosmetic double behind on its board tile so the board doesn't look
    // empty to a spectator. Purely local to each process (not networked) and
    // never interactable: its NetworkObject/NetworkBehaviour components are
    // disabled before Start() can run on them, so it never subscribes to any
    // combat events or responds to raycasts.
    private const string BattleStandInSuffix = " (Stand-In)";

    private void SpawnBattleStandIns(Figurine figure1, Figurine figure2)
    {
        Transform indicator1 = SpawnBattleStandIn(figure1);
        Transform indicator2 = SpawnBattleStandIn(figure2);

        if (indicator1 != null && indicator2 != null)
        {
            SpawnBattleLink(indicator1, indicator2);
        }
    }

    // Returns the spawned stand-in's battle indicator transform (for
    // SpawnBattleLink to connect), or null if nothing was spawned.
    private Transform SpawnBattleStandIn(Figurine originalFigurine)
    {
        if (originalFigurine == null || originalFigurine.CurrentSpacePos == null) { return null; }

        GameObject standIn = Instantiate(
            originalFigurine.gameObject,
            originalFigurine.CurrentSpacePos.transform.position,
            originalFigurine.transform.rotation);
        standIn.name = originalFigurine.name + BattleStandInSuffix;
        standIn.tag = "Untagged";

        // Disabling before destroying prevents Start() from ever firing on
        // these, even though the Destroy() itself is deferred to frame end.
        foreach (NetworkBehaviour networkBehaviour in standIn.GetComponentsInChildren<NetworkBehaviour>(true))
        {
            networkBehaviour.enabled = false;
            Destroy(networkBehaviour);
        }

        NetworkObject standInNetworkObject = standIn.GetComponent<NetworkObject>();
        if (standInNetworkObject != null) { Destroy(standInNetworkObject); }

        BoxCollider standInCollider = standIn.GetComponent<BoxCollider>();
        // Read before disabling - Collider.bounds still reflects the shape
        // correctly either way, but there's no reason to rely on that.
        float figureTopY = standInCollider != null ? standInCollider.bounds.max.y : standIn.transform.position.y + 1.6f;
        if (standInCollider != null) { standInCollider.enabled = false; }

        Transform standInUI = standIn.transform.Find("Figurine UI");
        if (standInUI != null) { standInUI.gameObject.SetActive(false); }

        GameObject indicatorPrefab = Resources.Load<GameObject>("VFX/BattleIndicator");
        if (indicatorPrefab == null)
        {
            Debug.LogWarning("[Multiplayer_GameManager] Resources/VFX/BattleIndicator prefab not found - run Tools > Combat > Rebuild Battle Indicator.");
            return null;
        }

        // Figurine roots carry their own (often small) baked-in scale, so
        // parenting with local-space semantics would shrink the prefab's
        // authored size/offset along with it. Instantiate unparented,
        // place it in world space off the stand-in's actual collider
        // height, then reparent with worldPositionStays so its world
        // scale/position are preserved regardless of the figure's scale.
        GameObject indicator = Instantiate(indicatorPrefab);
        indicator.transform.position = new Vector3(standIn.transform.position.x, figureTopY + 0.2f, standIn.transform.position.z);
        indicator.transform.SetParent(standIn.transform, true);
        return indicator.transform;
    }

    private static Material battleLinkMaterial;

    private void SpawnBattleLink(Transform pointA, Transform pointB)
    {
        GameObject linkObject = new GameObject("BattleLink");
        linkObject.transform.SetParent(pointA, false);

        LineRenderer lineRenderer = linkObject.AddComponent<LineRenderer>();
        lineRenderer.sharedMaterial = GetBattleLinkMaterial();
        lineRenderer.widthMultiplier = 0.06f;
        lineRenderer.numCapVertices = 2;

        BattleLink battleLink = linkObject.AddComponent<BattleLink>();
        battleLink.PointA = pointA;
        battleLink.PointB = pointB;
        battleLink.RadiusA = GetIndicatorRadius(pointA);
        battleLink.RadiusB = GetIndicatorRadius(pointB);
    }

    // Unity's default Quad primitive is a 1x1 square, so half its world-space
    // scale is an exact radius - more reliable than reading back a rotated
    // AABB from Renderer.bounds, since the icon is billboarded and rotating.
    private static float GetIndicatorRadius(Transform indicator)
    {
        Transform backdrop = indicator.Find("Backdrop");
        return backdrop != null ? backdrop.lossyScale.x * 0.5f : 0f;
    }

    private static Material GetBattleLinkMaterial()
    {
        if (battleLinkMaterial != null) { return battleLinkMaterial; }

        Shader shader = Shader.Find("Universal Render Pipeline/Unlit");
        if (shader == null) { shader = Shader.Find("Sprites/Default"); }

        Material mat = new Material(shader) { name = "BattleLinkMat" };
        Color energyColor = new Color(0.9f, 0.08f, 0.08f, 1f);
        if (mat.HasProperty("_BaseColor")) { mat.SetColor("_BaseColor", energyColor); }
        else if (mat.HasProperty("_Color")) { mat.SetColor("_Color", energyColor); }

        // Opaque, not additive/transparent: additive blending always lets the
        // board show through regardless of color intensity, which reads as
        // "transparent" no matter how bright it gets. A true opaque surface
        // is the only way to make it fully solid.
        if (mat.HasProperty("_Surface")) { mat.SetFloat("_Surface", 0f); }
        mat.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
        mat.SetOverrideTag("RenderType", "Opaque");
        if (mat.HasProperty("_ZWrite")) mat.SetFloat("_ZWrite", 1f);
        if (mat.HasProperty("_Cull")) mat.SetFloat("_Cull", (float)UnityEngine.Rendering.CullMode.Off);
        mat.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Geometry;

        battleLinkMaterial = mat;
        return mat;
    }

    private void DespawnBattleStandIn(Figurine originalFigurine)
    {
        if (originalFigurine == null) { return; }

        GameObject standIn = GameObject.Find(originalFigurine.name + BattleStandInSuffix);
        if (standIn != null) { Destroy(standIn); }
    }

    [ClientRpc]
    private void SpawnBattleStandInsClientRpc(NetworkObjectReference figure1Reference, NetworkObjectReference figure2Reference)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        figure1Reference.TryGet(out NetworkObject figure1NetworkObject);
        figure2Reference.TryGet(out NetworkObject figure2NetworkObject);
        SpawnBattleStandIns(
            figure1NetworkObject != null ? figure1NetworkObject.GetComponent<Figurine>() : null,
            figure2NetworkObject != null ? figure2NetworkObject.GetComponent<Figurine>() : null);
    }

    [ClientRpc]
    private void DespawnBattleStandInsClientRpc(NetworkObjectReference figure1Reference, NetworkObjectReference figure2Reference)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        if (figure1Reference.TryGet(out NetworkObject figure1NetworkObject))
        {
            DespawnBattleStandIn(figure1NetworkObject.GetComponent<Figurine>());
        }

        if (figure2Reference.TryGet(out NetworkObject figure2NetworkObject))
        {
            DespawnBattleStandIn(figure2NetworkObject.GetComponent<Figurine>());
        }
    }
    #endregion

    #region Move Effects
    IEnumerator InitiatingMoveEffects(Multiplayer_Player attacker, Multiplayer_Player defender)
    {
        yield return new WaitForSeconds(1f);

        Multiplayer_Player moveEffectPlayer = attacker;
        for (int i = 0; i < 2; i++)
        {
            // Over a copy, removing each effect from this player's queue once it's handled
            // (finished or cancelled), so nothing is skipped and nothing stays queued
            foreach (KeyValuePair<FigurineEffect.MoveEffects, int> moveEffect in moveEffectPlayer.moveEffects.ToList())
            {

                switch (moveEffect.Key)
                {
                    case MoveEffects.Pushback:
                        PushbackMoveEffect(moveEffectPlayer, moveEffect);
                        yield return new WaitUntil(() => waitingForCompletedMoveEffect == false);
                        break;
                    case MoveEffects.GrowingFlames:
                        activeMoveEffect = FigurineEffect.MoveEffects.GrowingFlames;
                        waitingForCompletedMoveEffect = true;
                        StartCoroutine(GrowingFlamesMoveEffect(moveEffectPlayer, attacker, defender));
                        yield return new WaitUntil(() => waitingForCompletedMoveEffect == false);
                        break;
                    default:
                        break;
                }

                moveEffectPlayer.moveEffects.Remove(moveEffect.Key);
                activeMoveEffect = FigurineEffect.MoveEffects.None;
            }

            moveEffectPlayer = defender;
        }

        MoveEffectState = MoveEffectStateEnum.INACTIVE;
        activeMoveEffect = FigurineEffect.MoveEffects.None;
        ChangeTurn();
        
    }

    private void PushbackMoveEffect(Multiplayer_Player moveEffectPlayer, KeyValuePair<FigurineEffect.MoveEffects, int> moveEffect)
    {
        activeMoveEffect = FigurineEffect.MoveEffects.Pushback;
        if (moveEffectPlayer == player1)
        {

            MoveEffectState = MoveEffectStateEnum.PLAYERTWO;
        }
        else if (moveEffectPlayer == player2)
        {
            MoveEffectState = MoveEffectStateEnum.PLAYERONE;
        }

        // Check Move Effect. A figure knocked out in the fight is already in the infirmary
        // (under its bench), and there's nothing to push.
        Figurine pushedFigure = moveEffectPlayer.playerBattleFigure;
        bool knockedOut = pushedFigure.CurrentSpacePos.transform.parent.name.Contains("Bench");
        List<Tile>[] enemyPossiblePositions = knockedOut ? null : pushedFigure.GetPossiblePositions();
        if (enemyPossiblePositions == null)
        {
            Multiplayer_GameManager.Instance.activeMoveEffect = FigurineEffect.MoveEffects.None;
            CancelMoveEffectClientRpc();
            waitingForCompletedMoveEffect = false;
            return;
        }
        InitiateMoveEffectClientRpc(moveEffect.Key.ToString(), MoveEffectState.ToString());
        waitingForCompletedMoveEffect = true;
    }

    private IEnumerator GrowingFlamesMoveEffect(Multiplayer_Player moveEffectPlayer, Multiplayer_Player attacker, Multiplayer_Player defender)
    {
        List<GameObject> adjacentFigurines = new List<GameObject>();

        // The burned figure's tile at the end of the fight, even if the hit knocked it out
        Figurine burnedFigure = moveEffectPlayer.playerBattleFigure;
        if (!fightTiles.TryGetValue(burnedFigure, out Tile currentTile))
        {
            currentTile = burnedFigure.CurrentSpacePos.GetComponent<Tile>();
        }

        // Grabs all the figurines on the board
        GameObject[] Figurines = GameObject.FindGameObjectsWithTag("Figurine");
        Multiplayer_Player moveEffectUser;
        if (moveEffectPlayer == attacker)
        {
            moveEffectUser = defender;
        }
        else
        {
            moveEffectUser = attacker;

        }

        // Checks each accessible tile connecting to the parent tile
        foreach (Tile possibleTargetTile in currentTile.AccessibleTiles)
        {
            foreach (GameObject figure in Figurines)
            {
                Figurine figureComponent = figure.GetComponent<Figurine>();

                // Never the move effect user's own figure (it's never in its
                // own AccessibleTiles anyway), the figure already taking the
                // main attack (to avoid double-hitting it), or anyone on the
                // user's own team - allies included.
                if (figure.name != moveEffectUser.playerBattleFigure.gameObject.name &&
                    figureComponent.Team != moveEffectUser.playerBattleFigure.Team)
                {
                    if (figureComponent.CurrentSpacePos == possibleTargetTile.gameObject)
                    {
                        if (figureComponent.isDefeated == false)
                        {
                            // Adds figure as a possible target
                            adjacentFigurines.Add(figure);
                            Debug.Log($"Added {figure.name} as a possible target for Growing Flames");
                        }
                    }
                }

            }
        }

        yield return new WaitForSeconds(0.1f);

        // If there are any adjacent figurines, apply damage to them: the base attack
        // (no Attack Up) of the figure that used Growing Flames
        Figurine flamesUser = moveEffectUser.playerBattleFigure;
        if (adjacentFigurines.Count > 0)
        {
            foreach (GameObject figure in adjacentFigurines)
            {
                // Apply damage to the adjacent figurine
                Figurine figurine = figure.GetComponent<Figurine>();
                figurine.incomingEffect.IncomingDamage += GameRules.GrowingFlamesSplashDamage(flamesUser.attackStat);
                figurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.Burn, 2);
                figurine.TakeEffect();
            }

            string figurineNames = string.Join(",", adjacentFigurines.ConvertAll(f => f.name).ToArray());
            Debug.Log($"Sending Growing Flames Effect to clients for figurines: {figurineNames}");
            GrowingFlamesEffectClientRpc(figurineNames, flamesUser.name);

            // After the client RPC, which looks the figures up by name: a rock is despawned here
            SplashDamageEvent?.Invoke();
        }

        moveEffectPlayer.NotifyMoveEffectCompleted();
        waitingForCompletedMoveEffect = false;
    }

    [ClientRpc]
    void GrowingFlamesEffectClientRpc(string figurines, string flamesUserName)
    {
        if (IsHost) { return; }    // The server side already did this on the host

        Debug.Log("Growing Flames Effect Client RPC called for figurines: " + figurines);
        string[] figurineNames = figurines.Split(',');
        Figurine flamesUser = GameObject.Find(flamesUserName).GetComponent<Figurine>();

        foreach (string figurineName in figurineNames)
        {
            GameObject figurineGO = GameObject.Find(figurineName);
            Figurine figurine = figurineGO.GetComponent<Figurine>();
            figurine.incomingEffect.IncomingDamage += GameRules.GrowingFlamesSplashDamage(flamesUser.attackStat);
            figurine.incomingEffect.EnemyDebuffsToApply.Add(FigurineEffect.StatusEffects.Burn, 2);
            figurine.TakeEffect();
        }
        SplashDamageEvent?.Invoke();
    }

    [ClientRpc]
    void InitiateMoveEffectClientRpc(string moveEffect, string newMoveEffectState)
    {
        // Updates the Game Battle State
        Enum.TryParse(newMoveEffectState, out MoveEffectStateEnum newMoveEffectStateEnum);
        MoveEffectState = newMoveEffectStateEnum;

        // Grabs the Move Effect Enum
        Enum.TryParse(moveEffect, out FigurineEffect.MoveEffects MoveEffectEnum);
        activeMoveEffect = MoveEffectEnum;

        // Announces that the move effect is currently being initiated
        OnInitiateMoveEffect?.Invoke(MoveEffectEnum);

    }

    [ClientRpc]
    void CancelMoveEffectClientRpc()
    {
        OnCancelledMoveEffect.Invoke();
    }

    void CompletedMoveEffect(Multiplayer_Player player)
    {
        waitingForCompletedMoveEffect = false;
    }

    #endregion

    #endregion
}
