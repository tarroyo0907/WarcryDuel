using Unity.Netcode;
using Unity.Netcode.Transports.SinglePlayer;

using UnityEngine;
using UnityEngine.SceneManagement;

// Runs a match against a bot entirely on this device: the app is an NGO host
// (server and client in one process) on a transport that opens no connection.
//
// Online matches are always dedicated server + two clients, so "this process is
// a host" is exactly "this is an offline match".
public static class OfflineMatch
{
    public const int HumanPlayerID = 1;
    public const int BotPlayerID = 2;

    public static readonly string[] BotTeam =
    {
        "Bulwark_Figurine", "Bastion_Figurine", "Kleptra_Figurine",
        "Shade_Figurine", "Rose_Figurine", "Ignitus_Figurine"
    };

    public static bool IsActive
    {
        get { return NetworkManager.Singleton != null && NetworkManager.Singleton.IsHost; }
    }

    /// <summary>
    /// The player number (1 or 2) controlled on this device, or 0 on the dedicated
    /// server. Not a network ID: the offline host is client 0 but plays as Player 1.
    /// </summary>
    public static int LocalPlayerID
    {
        get { return IsActive ? HumanPlayerID : (int)NetworkManager.Singleton.LocalClientId; }
    }

    public static bool Begin()
    {
        NetworkManager networkManager = NetworkManager.Singleton;
        if (networkManager == null || networkManager.IsListening) { return false; }

        // Online play needs its own transport back once this match shuts down
        NetworkTransport onlineTransport = networkManager.NetworkConfig.NetworkTransport;
        if (!networkManager.TryGetComponent(out SinglePlayerTransport offlineTransport))
        {
            offlineTransport = networkManager.gameObject.AddComponent<SinglePlayerTransport>();
        }
        networkManager.NetworkConfig.NetworkTransport = offlineTransport;

        if (!networkManager.StartHost())
        {
            Debug.LogError("Offline match failed to start the local host.");
            networkManager.NetworkConfig.NetworkTransport = onlineTransport;
            return false;
        }

        void RestoreTransport(bool wasHost)
        {
            networkManager.OnServerStopped -= RestoreTransport;
            networkManager.NetworkConfig.NetworkTransport = onlineTransport;
        }
        networkManager.OnServerStopped += RestoreTransport;

        SpawnBotPlayer(networkManager);
        networkManager.SceneManager.LoadScene("Battle", LoadSceneMode.Single);
        return true;
    }

    private static void SpawnBotPlayer(NetworkManager networkManager)
    {
        GameObject bot = Object.Instantiate(networkManager.NetworkConfig.PlayerPrefab);
        bot.name = "Bot Player";
        bot.GetComponent<Multiplayer_Player>().IsBot = true;
        bot.AddComponent<BotController>();

        // Spawn, not SpawnAsPlayerObject: the host's player object is the human
        bot.GetComponent<NetworkObject>().Spawn();
    }
}
