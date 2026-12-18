using System.Collections;

using UnityEngine;

using static Multiplayer_GameManager;

// Takes the bot's turns in an offline match. Placeholder: it only passes for now.
public class BotController : MonoBehaviour
{
    private const float ThinkingTime = 1.5f;

    private void Awake()
    {
        Multiplayer_GameManager.OnChangeTurn += TurnChanged;
    }

    private void OnDestroy()
    {
        Multiplayer_GameManager.OnChangeTurn -= TurnChanged;
    }

    private void TurnChanged(MultiplayerBattleState previousState, MultiplayerBattleState newState)
    {
        if (IsBotTurn(newState)) { StartCoroutine(TakeTurn()); }
    }

    private IEnumerator TakeTurn()
    {
        yield return new WaitForSeconds(ThinkingTime);

        if (IsBotTurn(Multiplayer_GameManager.Instance.GameBattleState)) { PlayerUI.EndTurnOnServer(); }
    }

    private static bool IsBotTurn(MultiplayerBattleState state)
    {
        return (int)state == OfflineMatch.BotPlayerID;
    }
}
