using System;
using System.Collections;
using UnityEngine;
using UnityEngine.SceneManagement;
using Photon.Pun;
using Photon.Realtime;

/// <summary>
/// [역할] 게임 씬(02_GameScene)에 진입한 플레이어의 아바타 프리팹을
/// 지정된 4개 모서리 스폰 포인트에 겹치지 않게 Photon 네트워크로 생성(Instantiate)하는 컴포넌트입니다.
/// 씬 동기화(AutomaticallySyncScene) 직후 발생할 수 있는 짧은 타이밍 지연을 코루틴으로 안전하게 대기합니다.
/// </summary>
public class RoomPlayerSpawner : MonoBehaviourPunCallbacks
{
    private const string LOBBY_SCENE_NAME = "01_LobbyScene";

    [Header("네트워크 아바타 스폰 설정")]
    [Tooltip("Assets/Resources 폴더 안에 있는 아바타 프리팹 이름 (정확히 일치해야 함)")]
    [SerializeField] private string playerPrefabName = "PlayerAvatar";

    [Tooltip("아레나 4개 모서리 스폰 포인트 (P1~P4 순서대로 연결)")]
    [SerializeField] private Transform[] spawnPoints;

    [Header("네트워크 동기화 대기 및 안전장치")]
    [Tooltip("씬 전환 직후 Photon 방 입장/메시지 큐 준비를 기다릴 최대 시간(초)")]
    [SerializeField] private float maxWaitSeconds = 2.0f;

    [Tooltip("로비를 거치지 않고 02_GameScene을 바로 실행했을 때 자동으로 01_LobbyScene으로 이동할지 여부")]
    [SerializeField] private bool redirectToLobbyIfNotInRoom = true;

    // 현재 로컬 PC가 조종하는 본인 아바타 오브젝트 참조 (타 스크립트에서 손쉽게 접근용)
    public static GameObject LocalPlayerObject { get; private set; }

    // 인스펙터에 스폰 포인트가 누락되었을 때 사용할 기획서 5.2 기준 기본 모서리 좌표
    private static readonly Vector3[] DefaultCornerPositions = new Vector3[]
    {
        new Vector3(-17f, 0f,  17f), // P1 (좌상단)
        new Vector3( 17f, 0f,  17f), // P2 (우상단)
        new Vector3(-17f, 0f, -17f), // P3 (좌하단)
        new Vector3( 17f, 0f, -17f)  // P4 (우하단)
    };

    /// <summary>
    /// Unity 에디터에서 Play를 껐다 켤 때 정적 변수(LocalPlayerObject)가 남지 않도록 매 실행마다 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        LocalPlayerObject = null;
    }

    private void Start()
    {
        // 씬 로드 첫 프레임에 바로 포기하지 않고, 코루틴으로 Photon 방 동기화 완료를 안전하게 대기
        StartCoroutine(CoWaitAndSpawnLocalPlayer());
    }

    /// <summary>
    /// Photon 방 입장(InRoom)과 메시지 큐 활성화를 확인한 뒤 로컬 아바타를 생성하는 코루틴입니다.
    /// </summary>
    private IEnumerator CoWaitAndSpawnLocalPlayer()
    {
        float elapsed = 0f;

        // 비방장이 씬 동기화로 입장할 때 메시지 큐가 열릴 때까지 최대 maxWaitSeconds 동안 대기
        while ((!PhotonNetwork.InRoom || !PhotonNetwork.IsMessageQueueRunning) && elapsed < maxWaitSeconds)
        {
            elapsed += Time.unscaledDeltaTime;
            yield return null;
        }

        // 대기 후에도 방에 입장한 상태가 아니라면 02_GameScene을 단독 실행한 것으로 판단
        if (!PhotonNetwork.InRoom)
        {
            Debug.LogWarning(
                $"[RoomPlayerSpawner] Photon 방에 입장하지 않은 상태(현재 상태: {PhotonNetwork.NetworkClientState})로 02_GameScene이 열렸습니다. " +
                "반드시 01_LobbyScene에서 실행해 주세요."
            );

            if (redirectToLobbyIfNotInRoom)
            {
                SceneManager.LoadScene(LOBBY_SCENE_NAME);
            }
            yield break;
        }

        // 방 인원 목록과 기존 플레이어의 Buffered Instantiate 메시지가 반영되도록 1프레임 대기
        yield return null;

        if (LocalPlayerObject == null)
        {
            SpawnLocalPlayer();
        }
    }

    /// <summary>
    /// 현재 로컬 플레이어의 슬롯 번호(0~3)를 계산해 지정 모서리에 아바타를 네트워크 생성합니다.
    /// </summary>
    private void SpawnLocalPlayer()
    {
        int slotIndex = GetLocalPlayerSlotIndex();
        Vector3 spawnPos = GetSpawnPositionByIndex(slotIndex);

        // 아바타가 스폰 직후 맵 정중앙(0, 0, 0)의 포털 방향을 바라보도록 회전값 계산
        Vector3 lookDir = Vector3.zero - spawnPos;
        lookDir.y = 0f;
        Quaternion spawnRot = (lookDir.sqrMagnitude > 0.001f)
            ? Quaternion.LookRotation(lookDir.normalized)
            : Quaternion.identity;

        // PhotonNetwork.Instantiate는 Assets/Resources/ 폴더의 프리팹을 모든 참가자 화면에 동시 생성합니다.
        LocalPlayerObject = PhotonNetwork.Instantiate(playerPrefabName, spawnPos, spawnRot);

        // 커스텀 프로퍼티 전파 지연 시에도 모든 PC에 정확한 컬러·장식이 즉시 보이도록 Buffered RPC 보강 전송
        if (LocalPlayerObject != null)
        {
            PhotonView pv = LocalPlayerObject.GetComponent<PhotonView>();
            if (pv != null)
            {
                int colorIdx = 0;
                int accIdx = 0;

                if (PhotonNetwork.LocalPlayer.CustomProperties.TryGetValue(PlayerCustomization.PROP_COLOR_INDEX, out object cObj))
                    colorIdx = (int)cObj;

                if (PhotonNetwork.LocalPlayer.CustomProperties.TryGetValue(PlayerCustomization.PROP_ACC_INDEX, out object aObj))
                    accIdx = (int)aObj;

                pv.RPC(nameof(PlayerCustomization.RPC_ApplyAppearance), RpcTarget.AllBuffered, colorIdx, accIdx);
            }
        }

        Debug.Log(
            $"[RoomPlayerSpawner] 스폰 완료 | 방: '{PhotonNetwork.CurrentRoom.Name}' | " +
            $"인원: {PhotonNetwork.CurrentRoom.PlayerCount}명 | 닉네임: '{PhotonNetwork.NickName}' | " +
            $"슬롯: P{slotIndex + 1} | 좌표: {spawnPos}"
        );
    }

    /// <summary>
    /// 방에 접속 중인 플레이어들을 ActorNumber 오름차순으로 정렬해
    /// 로컬 플레이어가 몇 번째 자리(0~3)인지 결정합니다. (중도 퇴장·재입장 시에도 겹침 방지)
    /// </summary>
    public int GetLocalPlayerSlotIndex()
    {
        Player[] players = PhotonNetwork.PlayerList;
        if (players == null || players.Length == 0)
            return 0;

        // ActorNumber 기준으로 정렬해 모든 클라이언트에서 동일한 순서 보장
        Array.Sort(players, (a, b) => a.ActorNumber.CompareTo(b.ActorNumber));

        for (int i = 0; i < players.Length; i++)
        {
            if (players[i] == PhotonNetwork.LocalPlayer)
            {
                return i % 4;
            }
        }

        return (PhotonNetwork.LocalPlayer.ActorNumber - 1) % 4;
    }

    /// <summary>
    /// 특정 슬롯 인덱스(0~3)에 해당하는 스폰 좌표를 반환합니다.
    /// </summary>
    public Vector3 GetSpawnPositionByIndex(int index)
    {
        int safeIndex = Mathf.Abs(index);

        if (spawnPoints != null && spawnPoints.Length > 0)
        {
            Transform target = spawnPoints[safeIndex % spawnPoints.Length];
            if (target != null)
            {
                return target.position;
            }
        }

        return DefaultCornerPositions[safeIndex % DefaultCornerPositions.Length];
    }

    private void OnDestroy()
    {
        // 씬이 언로드되거나 에디터 Play가 종료될 때 정적 참조 정리
        LocalPlayerObject = null;
    }

    /// <summary>
    /// [네트워크 콜백] 방을 나갔을 때 로컬 아바타 참조를 비우고 로비 씬으로 복귀합니다.
    /// </summary>
    public override void OnLeftRoom()
    {
        LocalPlayerObject = null;
        SceneManager.LoadScene(LOBBY_SCENE_NAME);
    }
}