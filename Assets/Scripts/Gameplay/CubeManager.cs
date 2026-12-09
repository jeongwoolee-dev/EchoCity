using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using Photon.Pun;
using Photon.Realtime;

/// <summary>
/// [역할] 데이터 큐브의 스폰(8개 포인트 중 최대 3개 동시 유지), 반납 후 3초 재생성,
/// 플레이어 획득(1인 1개 제한 · 머리 위 회전 큐브 표시 · 이속 15% 감소),
/// 대시 충돌 시 큐브 강탈(피해자 1.0초 스턴), 그리고 M6 AI 드론 충돌 드롭까지
/// 모든 큐브 소유권 판정을 MasterClient 단일 권한으로 동기화하는 매니저입니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
public class CubeManager : MonoBehaviourPunCallbacks
{
    /// <summary>
    /// 바닥에 스폰되어 있는 개별 데이터 큐브의 상태 정보를 보관하는 내부 클래스입니다.
    /// </summary>
    private class ActiveGroundCube
    {
        public int CubeId;                  // 네트워크 동기화용 고유 큐브 번호
        public int SpawnPointIndex;         // 고정 스폰 포인트 인덱스 (드롭된 큐브는 -1)
        public GameObject VisualObject;     // 씬에 생성된 3D 큐브 오브젝트
        public Vector3 BasePosition;        // 상하 부유 연출의 기준 좌표
        public int BlockedActorNumber;      // 재획득 금지 대상 플레이어 (AI 드론/대시 드롭 시 사용, 없으면 -1)
        public float BlockedUntilTime;      // 재획득 금지 해제 시각 (Time.time 기준)
    }

    public static CubeManager Instance { get; private set; }

    [Header("큐브 프리팹 및 8개 스폰 포인트 (Inspector 연결)")]
    [Tooltip("Assets/Prefabs/DataCube 프리팹을 드래그해 연결하세요.")]
    [SerializeField] private GameObject dataCubePrefab;

    [Tooltip("맵 내·외곽 대칭 8개 큐브 스폰 포인트")]
    [SerializeField] private Transform[] cubeSpawnPoints;

    [Header("큐브 규칙 수치 (기획서 3.3 기준)")]
    [Tooltip("경기 중 아레나에 동시 유지할 최대 데이터 큐브 수")]
    [SerializeField] private int maxActiveCubes = 3;

    [Tooltip("큐브 반납 완료 후 빈 스폰 포인트에 1개 재생성되기까지의 대기 시간 (초)")]
    [SerializeField] private float respawnDelaySeconds = 3.0f;

    [Tooltip("바닥 큐브를 자동으로 획득하는 판정 반경 (m)")]
    [SerializeField] private float pickupRadius = 1.45f;

    [Tooltip("대시 강탈 시 피해자에게 부여할 스턴 시간 (초)")]
    [SerializeField] private float dashStealStunDuration = 1.0f;

    [Tooltip("네트워크 지연을 보정하기 위한 대시 중 근접 강탈 보조 판정 거리 (m)")]
    [SerializeField] private float dashStealAssistRadius = 1.55f;

    [Header("시각 연출 (회전 · 부유)")]
    [SerializeField] private float groundCubeHeight = 0.75f;
    [SerializeField] private float groundCubeRotateSpeed = 80f;
    [SerializeField] private float carriedCubeRotateSpeed = 140f;
    [SerializeField] private float groundBobAmplitude = 0.14f;
    [SerializeField] private float groundBobSpeed = 2.6f;

    // === 내부 네트워크 상태 관리 ===
    private readonly Dictionary<int, ActiveGroundCube> groundCubes = new Dictionary<int, ActiveGroundCube>();
    private readonly HashSet<int> cubeHolderActors = new HashSet<int>();
    private readonly Dictionary<int, Transform> carriedVisualByActor = new Dictionary<int, Transform>();
    private readonly List<Coroutine> pendingRespawnCoroutines = new List<Coroutine>();

    // 방장 전용 큐브 ID 발급기
    private int nextCubeId = 1;

    // 로컬 요청 중복 전송 방지 쿨타임
    private float lastPickupRequestTime = -10f;
    private float lastStealRequestTime = -10f;
    private float playerVisualScanTimer = 0f;

    // 연관 컴포넌트 참조
    private PlayerController localPlayerController;
    private ChatManager chatManager;
    private bool isSubscribedToGameManager = false;

    // 인스펙터 스폰 포인트 누락 시 사용할 대칭 8개 기본 좌표 (벽체와 완전 분리된 안전 좌표)
    private static readonly Vector3[] DefaultCubeSpawnPositions = new Vector3[]
    {
        new Vector3(-17f, 0f,   8f), // 외곽 좌상
        new Vector3( 17f, 0f,   8f), // 외곽 우상
        new Vector3(-17f, 0f,  -8f), // 외곽 좌하
        new Vector3( 17f, 0f,  -8f), // 외곽 우하
        new Vector3(  0f, 0f,  10f), // 내곽 북
        new Vector3(  0f, 0f, -10f), // 내곽 남
        new Vector3(-10f, 0f,   0f), // 내곽 서
        new Vector3( 10f, 0f,   0f)  // 내곽 동
    };

    /// <summary>
    /// 에디터 Play 재시작 시 정적 싱글톤 참조를 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticInstance()
    {
        Instance = null;
    }

    private void Awake()
    {
        if (Instance != null && Instance != this)
        {
            Destroy(gameObject);
            return;
        }
        Instance = this;

        chatManager = FindFirstObjectByType<ChatManager>();
    }

    private void Start()
    {
        SubscribeGameManagerEvents();
        ScanAndCacheCarriedCubeVisuals();

        // 이미 경기 중(Playing)인 상태라면 방장이 초기 큐브 3개를 보충 스폰
        if (GameManager.Instance != null && GameManager.Instance.CurrentState == GameState.Playing)
        {
            if (PhotonNetwork.IsMasterClient)
            {
                SpawnInitialCubesByMasterClient();
            }
        }
    }

    private void Update()
    {
        SubscribeGameManagerEvents();
        EnsureLocalPlayerHook();

        // 1. 주기적으로 새로 입장한 플레이어의 머리 위 큐브(CarriedCubeVisual) 오브젝트 캐싱
        playerVisualScanTimer += Time.deltaTime;
        if (playerVisualScanTimer >= 0.5f)
        {
            playerVisualScanTimer = 0f;
            ScanAndCacheCarriedCubeVisuals();
        }

        // 2. 바닥 큐브 및 플레이어 머리 위 보유 큐브 회전·부유 애니메이션 갱신
        AnimateAllCubeVisuals();

        // 3. 본 경기(Playing) 중일 때만 로컬 플레이어의 획득/대시 강탈 판정 수행
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing)
            return;

        CheckLocalCubePickup();
        CheckLocalDashProximitySteal();
    }

    /// <summary>
    /// GameManager의 상태 전환 이벤트를 안전하게 1회만 구독합니다.
    /// </summary>
    private void SubscribeGameManagerEvents()
    {
        if (isSubscribedToGameManager || GameManager.Instance == null)
            return;

        GameManager.Instance.OnGameStateChanged += HandleGameStateChanged;
        isSubscribedToGameManager = true;
    }

    /// <summary>
    /// 본인 아바타의 PlayerController를 찾아 대시 충돌 이벤트(OnDashHitOtherPlayer)를 구독합니다.
    /// </summary>
    private void EnsureLocalPlayerHook()
    {
        if (localPlayerController != null)
            return;

        GameObject localObj = RoomPlayerSpawner.LocalPlayerObject;
        if (localObj == null) return;

        localPlayerController = localObj.GetComponent<PlayerController>();
        if (localPlayerController != null)
        {
            localPlayerController.OnDashHitOtherPlayer += HandleLocalDashHitPlayer;
        }
    }

    /// <summary>
    /// 경기 상태(WaitingRoom / Playing / Result) 변경 시 큐브 생성 및 초기화를 처리합니다.
    /// </summary>
    private void HandleGameStateChanged(GameState newState)
    {
        // 대기 광장이나 결과창으로 전환되면 맵 위 모든 큐브와 보유 상태를 깨끗이 정리
        ClearAllCubesAndHoldersLocal();

        if (newState == GameState.Playing && PhotonNetwork.IsMasterClient)
        {
            nextCubeId = 1;
            SpawnInitialCubesByMasterClient();
        }
    }

    // =========================================================================
    // [MasterClient 전용] 큐브 초기 스폰 · 3초 후 재생성 · 반납 · 드롭 승인
    // =========================================================================

    /// <summary>
    /// 경기 시작 시 8개 스폰 포인트 중 겹치지 않는 무작위 위치에 최대 3개의 큐브를 생성합니다.
    /// </summary>
    private void SpawnInitialCubesByMasterClient()
    {
        if (!PhotonNetwork.IsMasterClient) return;

        int totalInPlay = groundCubes.Count + cubeHolderActors.Count;
        int needCount = maxActiveCubes - totalInPlay;

        for (int i = 0; i < needCount; i++)
        {
            SpawnSingleCubeAtRandomEmptyPointByMasterClient();
        }
    }

    /// <summary>
    /// 현재 큐브가 놓여 있지 않은 빈 스폰 포인트 중 하나를 무작위로 골라 전체 클라이언트에 스폰 RPC를 전송합니다.
    /// </summary>
    private void SpawnSingleCubeAtRandomEmptyPointByMasterClient()
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

        int pointCount = GetSpawnPointCount();
        List<int> emptyIndices = new List<int>();

        for (int i = 0; i < pointCount; i++)
        {
            if (!IsSpawnPointOccupied(i))
            {
                emptyIndices.Add(i);
            }
        }

        if (emptyIndices.Count == 0) return;

        int chosenIndex = emptyIndices[Random.Range(0, emptyIndices.Count)];
        Vector3 spawnPos = GetSpawnPointPosition(chosenIndex);
        int cubeId = nextCubeId++;

        photonView.RPC(nameof(RPC_SpawnGroundCube), RpcTarget.All, cubeId, chosenIndex, spawnPos, -1, 0f);
    }

    /// <summary>
    /// 큐브 반납 또는 플레이어 퇴장 시 지정 시간(기본 3초) 후 빈 스폰 포인트에 1개를 재생성합니다.
    /// </summary>
    private IEnumerator CoRespawnCubeAfterDelay(float delay)
    {
        yield return new WaitForSeconds(delay);

        if (!PhotonNetwork.IsMasterClient) yield break;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) yield break;

        int totalInPlay = groundCubes.Count + cubeHolderActors.Count;
        if (totalInPlay < maxActiveCubes)
        {
            SpawnSingleCubeAtRandomEmptyPointByMasterClient();
        }
    }

    /// <summary>
    /// [M5-3 PortalZone 연동] 로컬 플레이어가 중앙 포털에서 1.5초 반납을 완료했을 때 호출합니다.
    /// </summary>
    public void RequestDeliverLocalCube()
    {
        if (!PhotonNetwork.InRoom) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

        int localActor = PhotonNetwork.LocalPlayer.ActorNumber;
        if (!IsActorHoldingCube(localActor)) return;

        photonView.RPC(nameof(RPC_RequestDeliverCube), RpcTarget.MasterClient, localActor);
    }

    /// <summary>
    /// [M6 GuardDroneAI 연동 - MasterClient 전용]
    /// AI 경비 드론과 충돌한 플레이어가 큐브를 들고 있다면 바닥에 드롭하고 원래 소유자에게 2초간 재획득을 금지합니다.
    /// </summary>
    public void DropCubeFromPlayerByMasterClient(int victimActor, Vector3 dropWorldPos, float rePickupLockSeconds = 2.0f)
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;
        if (!cubeHolderActors.Contains(victimActor)) return;

        Vector3 safePos = ClampInsideArena(dropWorldPos);
        int newCubeId = nextCubeId++;

        photonView.RPC(
            nameof(RPC_DropCubeFromPlayer),
            RpcTarget.All,
            victimActor,
            newCubeId,
            safePos,
            rePickupLockSeconds,
            -1 // AI 드론 드롭(공격자 없음)
        );
    }

    // =========================================================================
    // 로컬 클라이언트 판정 (바닥 큐브 획득 · 대시 강탈 요청)
    // =========================================================================

    /// <summary>
    /// 로컬 아바타가 바닥 큐브 반경(1.45m)에 닿으면 MasterClient에 획득 승인을 요청합니다.
    /// </summary>
    private void CheckLocalCubePickup()
    {
        if (localPlayerController == null || !localPlayerController.photonView.IsMine) return;
        if (localPlayerController.IsStunned) return;

        int localActor = PhotonNetwork.LocalPlayer.ActorNumber;

        // 1인 최대 1개 보유 제한 확인
        if (IsActorHoldingCube(localActor)) return;
        if (Time.time - lastPickupRequestTime < 0.2f) return;

        Vector3 playerPos = localPlayerController.transform.position;
        float sqrRadius = pickupRadius * pickupRadius;

        foreach (var pair in groundCubes)
        {
            ActiveGroundCube cube = pair.Value;
            if (cube == null || cube.VisualObject == null) continue;

            // 드롭 직후 원래 소유자 재획득 금지 시간(예: 2초) 체크
            if (cube.BlockedActorNumber == localActor && Time.time < cube.BlockedUntilTime)
                continue;

            Vector3 diff = playerPos - cube.BasePosition;
            diff.y = 0f;

            if (diff.sqrMagnitude <= sqrRadius)
            {
                lastPickupRequestTime = Time.time;
                photonView.RPC(nameof(RPC_RequestPickupCube), RpcTarget.MasterClient, cube.CubeId, localActor);
                break;
            }
        }
    }

    /// <summary>
    /// PlayerController 물리 충돌 이벤트로 대시 중 다른 플레이어와 부딪혔을 때 강탈을 요청합니다.
    /// </summary>
    private void HandleLocalDashHitPlayer(PhotonView otherPlayerView)
    {
        if (otherPlayerView == null || otherPlayerView.Owner == null) return;
        TryRequestDashSteal(otherPlayerView.Owner.ActorNumber, otherPlayerView.transform.position);
    }

    /// <summary>
    /// 네트워크 보간 지연을 보완하기 위해 대시 중 근접한 큐브 보유자를 보조 감지하여 강탈을 요청합니다.
    /// </summary>
    private void CheckLocalDashProximitySteal()
    {
        if (localPlayerController == null || !localPlayerController.IsDashing) return;
        if (Time.time - lastStealRequestTime < 0.35f) return;

        int localActor = PhotonNetwork.LocalPlayer.ActorNumber;
        Vector3 myPos = localPlayerController.transform.position;
        float sqrAssistRadius = dashStealAssistRadius * dashStealAssistRadius;

        PlayerController[] allPlayers = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController other in allPlayers)
        {
            if (other == null || other == localPlayerController) continue;
            if (other.photonView == null || other.photonView.Owner == null) continue;

            int otherActor = other.photonView.Owner.ActorNumber;
            if (otherActor == localActor || !IsActorHoldingCube(otherActor)) continue;

            Vector3 diff = myPos - other.transform.position;
            diff.y = 0f;

            if (diff.sqrMagnitude <= sqrAssistRadius)
            {
                TryRequestDashSteal(otherActor, other.transform.position);
                break;
            }
        }
    }

    private void TryRequestDashSteal(int victimActor, Vector3 victimPosition)
    {
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;
        if (Time.time - lastStealRequestTime < 0.35f) return;
        if (!IsActorHoldingCube(victimActor)) return;

        int attackerActor = PhotonNetwork.LocalPlayer.ActorNumber;
        if (attackerActor == victimActor) return;

        lastStealRequestTime = Time.time;
        photonView.RPC(nameof(RPC_RequestDashSteal), RpcTarget.MasterClient, attackerActor, victimActor, victimPosition);
    }

    // =========================================================================
    // [네트워크 RPC] MasterClient 승인부 (동시 획득·강탈 경합 원천 차단)
    // =========================================================================

    /// <summary>
    /// [MasterClient 수신] 바닥 큐브 획득 요청을 검증하고 승인되면 모든 클라이언트에 브로드캐스트합니다.
    /// </summary>
    [PunRPC]
    private void RPC_RequestPickupCube(int cubeId, int requesterActor)
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;
        if (cubeHolderActors.Contains(requesterActor)) return;

        if (!groundCubes.TryGetValue(cubeId, out ActiveGroundCube cube))
            return;

        if (cube.BlockedActorNumber == requesterActor && Time.time < cube.BlockedUntilTime)
            return;

        photonView.RPC(nameof(RPC_ConfirmPickupCube), RpcTarget.All, cubeId, requesterActor);
    }

    /// <summary>
    /// [MasterClient 수신] 대시 강탈 요청을 검증하고 피해자 1.0초 스턴 + 큐브 탈취(또는 바닥 드롭)를 실행합니다.
    /// </summary>
    [PunRPC]
    private void RPC_RequestDashSteal(int attackerActor, int victimActor, Vector3 victimPosition)
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;
        if (attackerActor == victimActor) return;
        if (!cubeHolderActors.Contains(victimActor)) return;

        // 1. 피해자 플레이어에게 1.0초 스턴 RPC 전송
        PhotonView victimView = FindPlayerPhotonViewByActor(victimActor);
        if (victimView != null)
        {
            victimView.RPC(nameof(PlayerController.RPC_ApplyStun), RpcTarget.All, dashStealStunDuration);
        }

        // 2. 공격자의 대시 강탈 횟수 기록 (+1)
        GameManager.Instance.AddStealCountByMasterClient(attackerActor);

        // 3. 기획서 3.3 분기: 공격자가 이미 큐브를 들고 있다면 바닥에 드롭, 아니면 즉시 강탈
        if (cubeHolderActors.Contains(attackerActor))
        {
            Vector3 safeDropPos = ClampInsideArena(victimPosition);
            int newCubeId = nextCubeId++;
            photonView.RPC(
                nameof(RPC_DropCubeFromPlayer),
                RpcTarget.All,
                victimActor,
                newCubeId,
                safeDropPos,
                1.5f,
                attackerActor
            );
        }
        else
        {
            photonView.RPC(nameof(RPC_TransferCubeOnSteal), RpcTarget.All, victimActor, attackerActor);
        }
    }

    /// <summary>
    /// [MasterClient 수신] 중앙 포털 반납 완료 요청을 승인하고 점수(+1) 및 3초 뒤 재생성을 예약합니다.
    /// </summary>
    [PunRPC]
    private void RPC_RequestDeliverCube(int actorNumber)
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;
        if (!cubeHolderActors.Contains(actorNumber)) return;

        // 1. 모든 클라이언트에서 보유 큐브 제거 및 반납 알림
        photonView.RPC(nameof(RPC_ConfirmDeliverCube), RpcTarget.All, actorNumber);

        // 2. GameManager 점수 +1 반영 (5점 달성 시 여기서 즉시 경기 종료됨)
        GameManager.Instance.AddScoreByMasterClient(actorNumber, 1);

        // 3. 경기가 아직 진행 중이라면 3초 후 빈 스폰 포인트에 새 큐브 1개 재생성 예약
        if (GameManager.Instance.CurrentState == GameState.Playing)
        {
            Coroutine co = StartCoroutine(CoRespawnCubeAfterDelay(respawnDelaySeconds));
            pendingRespawnCoroutines.Add(co);
        }
    }

    // =========================================================================
    // [네트워크 RPC] 모든 클라이언트 화면·상태 동시 반영부
    // =========================================================================

    [PunRPC]
    private void RPC_SpawnGroundCube(int cubeId, int spawnPointIndex, Vector3 spawnPos, int blockedActor, float lockDuration)
    {
        SpawnGroundCubeLocal(cubeId, spawnPointIndex, spawnPos, blockedActor, lockDuration);
    }

    [PunRPC]
    private void RPC_ConfirmPickupCube(int cubeId, int holderActor)
    {
        RemoveGroundCubeLocal(cubeId);
        SetActorHoldingCubeLocal(holderActor, true);

        if (chatManager != null)
        {
            chatManager.AddSystemMessage($"{GetNickname(holderActor)} 님이 데이터 큐브를 획득했습니다!");
        }
    }

    [PunRPC]
    private void RPC_TransferCubeOnSteal(int victimActor, int attackerActor)
    {
        SetActorHoldingCubeLocal(victimActor, false);
        SetActorHoldingCubeLocal(attackerActor, true);

        if (chatManager != null)
        {
            chatManager.AddSystemMessage($"{GetNickname(attackerActor)} 님이 대시로 {GetNickname(victimActor)} 님의 큐브를 강탈했습니다!");
        }
    }

    [PunRPC]
    private void RPC_DropCubeFromPlayer(int victimActor, int newCubeId, Vector3 dropPos, float lockDuration, int attackerActor)
    {
        SetActorHoldingCubeLocal(victimActor, false);
        SpawnGroundCubeLocal(newCubeId, -1, dropPos, victimActor, lockDuration);

        if (chatManager != null)
        {
            if (attackerActor > 0)
            {
                chatManager.AddSystemMessage($"{GetNickname(attackerActor)} 님의 대시로 {GetNickname(victimActor)} 님의 큐브가 바닥에 떨어졌습니다!");
            }
            else
            {
                chatManager.AddSystemMessage($"AI 경비 드론의 공격으로 {GetNickname(victimActor)} 님의 큐브가 떨어졌습니다!");
            }
        }
    }

    [PunRPC]
    private void RPC_ConfirmDeliverCube(int actorNumber)
    {
        SetActorHoldingCubeLocal(actorNumber, false);

        if (chatManager != null)
        {
            chatManager.AddSystemMessage($"{GetNickname(actorNumber)} 님이 중앙 포털에 데이터 큐브를 반납했습니다! (+1점)");
        }
    }

    // =========================================================================
    // 로컬 비주얼 · 보유 상태 제어 및 유틸리티
    // =========================================================================

    private void SpawnGroundCubeLocal(int cubeId, int spawnPointIndex, Vector3 position, int blockedActor, float lockDuration)
    {
        if (groundCubes.ContainsKey(cubeId)) return;

        GameObject cubeObj = null;
        Vector3 basePos = new Vector3(position.x, groundCubeHeight, position.z);

        if (dataCubePrefab != null)
        {
            cubeObj = Instantiate(dataCubePrefab, basePos, Quaternion.identity);
            cubeObj.name = $"DataCube_{cubeId}";
        }
        else
        {
            Debug.LogWarning("[CubeManager] DataCube 프리팹이 Inspector에 연결되지 않았습니다.");
        }

        groundCubes[cubeId] = new ActiveGroundCube
        {
            CubeId = cubeId,
            SpawnPointIndex = spawnPointIndex,
            VisualObject = cubeObj,
            BasePosition = basePos,
            BlockedActorNumber = blockedActor,
            BlockedUntilTime = (lockDuration > 0f) ? (Time.time + lockDuration) : 0f
        };
    }

    private void RemoveGroundCubeLocal(int cubeId)
    {
        if (groundCubes.TryGetValue(cubeId, out ActiveGroundCube cube))
        {
            if (cube != null && cube.VisualObject != null)
            {
                Destroy(cube.VisualObject);
            }
            groundCubes.Remove(cubeId);
        }
    }

    /// <summary>
    /// 특정 플레이어의 큐브 보유 상태, 머리 위 회전 큐브 표시, 이동속도 페널티(5.1 m/s), GameManager 상태를 일괄 반영합니다.
    /// </summary>
    private void SetActorHoldingCubeLocal(int actorNumber, bool isHolding)
    {
        if (isHolding)
            cubeHolderActors.Add(actorNumber);
        else
            cubeHolderActors.Remove(actorNumber);

        // 1. GameManager 동점자 판정 및 스코어보드 보유 아이콘 연동
        if (GameManager.Instance != null)
        {
            GameManager.Instance.SetPlayerHoldingCube(actorNumber, isHolding);
        }

        // 2. 아바타 머리 위 발광 큐브(CarriedCubeVisual) 활성/비활성
        if (!carriedVisualByActor.ContainsKey(actorNumber))
        {
            ScanAndCacheCarriedCubeVisuals();
        }

        if (carriedVisualByActor.TryGetValue(actorNumber, out Transform carriedVisual) && carriedVisual != null)
        {
            carriedVisual.gameObject.SetActive(isHolding);
        }

        // 3. 본인 아바타라면 PlayerController 이동 속도 페널티(6.0 -> 5.1 m/s) 및 EchoEmitter 1.5초 신호 자동 연동
        if (PhotonNetwork.InRoom && PhotonNetwork.LocalPlayer.ActorNumber == actorNumber)
        {
            EnsureLocalPlayerHook();
            if (localPlayerController != null)
            {
                localPlayerController.SetHoldingCube(isHolding);
            }
        }
    }

    /// <summary>
    /// 경기 종료 또는 대기 광장 복귀 시 맵의 모든 바닥 큐브와 플레이어 머리 위 큐브를 초기화합니다.
    /// </summary>
    private void ClearAllCubesAndHoldersLocal()
    {
        foreach (Coroutine co in pendingRespawnCoroutines)
        {
            if (co != null) StopCoroutine(co);
        }
        pendingRespawnCoroutines.Clear();

        foreach (var pair in groundCubes)
        {
            if (pair.Value != null && pair.Value.VisualObject != null)
            {
                Destroy(pair.Value.VisualObject);
            }
        }
        groundCubes.Clear();
        cubeHolderActors.Clear();

        foreach (var pair in carriedVisualByActor)
        {
            if (pair.Value != null)
            {
                pair.Value.gameObject.SetActive(false);
            }
        }

        if (localPlayerController != null)
        {
            localPlayerController.SetHoldingCube(false);
        }
    }

    /// <summary>
    /// 씬 내 모든 플레이어 아바타에서 'CarriedCubeVisual' 자식 오브젝트를 찾아 ActorNumber별로 캐싱합니다.
    /// </summary>
    private void ScanAndCacheCarriedCubeVisuals()
    {
        PlayerController[] players = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController pc in players)
        {
            if (pc == null || pc.photonView == null || pc.photonView.Owner == null) continue;

            int actorNum = pc.photonView.Owner.ActorNumber;
            if (!carriedVisualByActor.TryGetValue(actorNum, out Transform carriedTf) || carriedTf == null)
            {
                carriedTf = pc.transform.Find("CarriedCubeVisual");
                if (carriedTf != null)
                {
                    carriedVisualByActor[actorNum] = carriedTf;
                    carriedTf.gameObject.SetActive(cubeHolderActors.Contains(actorNum));
                }
            }
        }
    }

    /// <summary>
    /// 바닥에 놓인 큐브의 상하 부유·회전과 플레이어 머리 위 큐브의 회전을 매 프레임 갱신합니다.
    /// </summary>
    private void AnimateAllCubeVisuals()
    {
        float time = Time.time;

        foreach (var pair in groundCubes)
        {
            ActiveGroundCube cube = pair.Value;
            if (cube == null || cube.VisualObject == null) continue;

            Transform tf = cube.VisualObject.transform;
            tf.Rotate(new Vector3(0.45f, 1.0f, 0.25f), groundCubeRotateSpeed * Time.deltaTime, Space.World);

            float bobY = Mathf.Sin(time * groundBobSpeed + cube.CubeId) * groundBobAmplitude;
            tf.position = new Vector3(cube.BasePosition.x, cube.BasePosition.y + bobY, cube.BasePosition.z);
        }

        foreach (var pair in carriedVisualByActor)
        {
            Transform carriedTf = pair.Value;
            if (carriedTf != null && carriedTf.gameObject.activeSelf)
            {
                carriedTf.Rotate(Vector3.up, carriedCubeRotateSpeed * Time.deltaTime, Space.World);
            }
        }
    }

    // =========================================================================
    // 외부 조회용 공개 함수 (PortalZone, GuardDroneAI, PlayerItemHandler 연동)
    // =========================================================================

    public bool IsActorHoldingCube(int actorNumber) => cubeHolderActors.Contains(actorNumber);

    /// <summary>
    /// [M6 오버차지 소나 연동] 현재 바닥에 놓여 있는 모든 데이터 큐브의 월드 좌표 목록을 반환합니다.
    /// </summary>
    public List<Vector3> GetActiveGroundCubePositions()
    {
        List<Vector3> positions = new List<Vector3>();
        foreach (var pair in groundCubes)
        {
            if (pair.Value != null)
            {
                positions.Add(pair.Value.BasePosition);
            }
        }
        return positions;
    }

    /// <summary>
    /// [네트워크 콜백] 큐브를 들고 있던 플레이어가 방을 나가면 빈 큐브 1개를 보충 재생성합니다.
    /// </summary>
    public override void OnPlayerLeftRoom(Player otherPlayer)
    {
        if (otherPlayer == null) return;

        int leftActor = otherPlayer.ActorNumber;
        bool wasHolding = cubeHolderActors.Remove(leftActor);
        carriedVisualByActor.Remove(leftActor);

        if (wasHolding && PhotonNetwork.IsMasterClient &&
            GameManager.Instance != null && GameManager.Instance.CurrentState == GameState.Playing)
        {
            Coroutine co = StartCoroutine(CoRespawnCubeAfterDelay(1.0f));
            pendingRespawnCoroutines.Add(co);
        }
    }

    private bool IsSpawnPointOccupied(int pointIndex)
    {
        foreach (var pair in groundCubes)
        {
            if (pair.Value != null && pair.Value.SpawnPointIndex == pointIndex)
                return true;
        }
        return false;
    }

    private int GetSpawnPointCount()
    {
        return (cubeSpawnPoints != null && cubeSpawnPoints.Length > 0)
            ? cubeSpawnPoints.Length
            : DefaultCubeSpawnPositions.Length;
    }

    private Vector3 GetSpawnPointPosition(int index)
    {
        if (cubeSpawnPoints != null && cubeSpawnPoints.Length > 0)
        {
            Transform tf = cubeSpawnPoints[index % cubeSpawnPoints.Length];
            if (tf != null) return tf.position;
        }
        return DefaultCubeSpawnPositions[index % DefaultCubeSpawnPositions.Length];
    }

    private Vector3 ClampInsideArena(Vector3 rawPos)
    {
        return new Vector3(
            Mathf.Clamp(rawPos.x, -18.5f, 18.5f),
            0f,
            Mathf.Clamp(rawPos.z, -18.5f, 18.5f)
        );
    }

    private PhotonView FindPlayerPhotonViewByActor(int actorNumber)
    {
        PlayerController[] players = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController pc in players)
        {
            if (pc != null && pc.photonView != null && pc.photonView.Owner != null &&
                pc.photonView.Owner.ActorNumber == actorNumber)
            {
                return pc.photonView;
            }
        }
        return null;
    }

    private string GetNickname(int actorNumber)
    {
        if (PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null)
        {
            Player p = PhotonNetwork.CurrentRoom.GetPlayer(actorNumber);
            if (p != null && !string.IsNullOrEmpty(p.NickName))
                return p.NickName;
        }
        return $"Player {actorNumber}";
    }

    private void OnDestroy()
    {
        if (GameManager.Instance != null && isSubscribedToGameManager)
        {
            GameManager.Instance.OnGameStateChanged -= HandleGameStateChanged;
        }

        if (localPlayerController != null)
        {
            localPlayerController.OnDashHitOtherPlayer -= HandleLocalDashHitPlayer;
        }

        if (Instance == this)
        {
            Instance = null;
        }
    }
}