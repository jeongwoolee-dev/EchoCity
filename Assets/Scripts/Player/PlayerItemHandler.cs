using System.Collections.Generic;
using UnityEngine;
using UnityEngine.EventSystems;
using TMPro;
using Photon.Pun;
using Photon.Realtime;

/// <summary>
/// 에코 시티의 3종 전략 아이템 타입 정의입니다. (기획서 6 기준)
/// </summary>
public enum EchoItemType
{
    None = -1,
    SilentBoots = 0,    // 사일런트 부츠: 6초간 이속 +20% 및 발자국 음파 완전 차단
    OverchargeSonar = 1,// 오버차지 소나: 3.5초간 본인 화면 반경 25m 큐브·적 강제 스캔 + AI 어그로
    EmpPulse = 2        // EMP 펄스: 반경 8m 적 음파 2초 침묵 + AI 드론 5초 정지
}

/// <summary>
/// [역할] 맵 외곽 4개 스폰 포인트의 아이템 생성·소멸(MasterClient 단일 권한),
/// 플레이어 획득 승인(1개 보유 제한), E키 발동, 3종 아이템 지속·광역 효과,
/// 그리고 우하단 HUDManager [E] 슬롯 UI 연동을 총괄하는 컴포넌트입니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
public class PlayerItemHandler : MonoBehaviourPun
{
    /// <summary>
    /// 아레나 바닥에 스폰된 개별 아이템의 네트워크 상태를 보관하는 내부 클래스입니다.
    /// </summary>
    private class ActiveGroundItem
    {
        public int ItemId;
        public int SpawnPointIndex;
        public EchoItemType ItemType;
        public GameObject VisualObject;
        public Vector3 BasePosition;
        public float DespawnTime; // MasterClient 기준 15초 미획득 소멸 시각
    }

    /// <summary>
    /// 오버차지 소나 발동 시 본인 화면에만 3.5초간 띄우는 큐브·적 위치 추적 마커입니다.
    /// </summary>
    private class SonarMarker
    {
        public GameObject MarkerObject;
        public Transform FollowTarget; // 적 플레이어를 실시간 추적 (바닥 큐브는 null)
        public Vector3 FixedPosition;
        public float ExpireTime;
    }

    public static PlayerItemHandler Instance { get; private set; }

    [Header("아이템 3종 프리팹 연결 (순서: 0=부츠, 1=소나, 2=EMP)")]
    [Tooltip("Assets/Prefabs의 Item_SilentBoots, Item_OverchargeSonar, Item_EMPPulse를 순서대로 연결")]
    [SerializeField] private GameObject[] itemPrefabs;

    [Header("맵 외곽 4개 스폰 포인트 (상·하·좌·우)")]
    [SerializeField] private Transform[] itemSpawnPoints;

    [Header("스폰 및 소멸 규칙 (기획서 6 기준)")]
    [Tooltip("경기 시작 후 첫 아이템이 등장하기까지의 초기 대기 시간 (초)")]
    [SerializeField] private float firstSpawnDelay = 10.0f;

    [Tooltip("아이템 생성 주기 (초, 기획서 기준 25초)")]
    [SerializeField] private float spawnInterval = 25.0f;

    [Tooltip("맵에 동시 유지할 최대 아이템 수 (기획서 기준 2개)")]
    [SerializeField] private int maxActiveItems = 2;

    [Tooltip("미획득 시 자동 소멸까지의 유지 시간 (초, 기획서 기준 15초)")]
    [SerializeField] private float uncollectedDespawnSeconds = 15.0f;

    [Tooltip("바닥 아이템을 획득하는 판정 반경 (m)")]
    [SerializeField] private float pickupRadius = 1.45f;

    [Header("아이템별 세부 수치 (기획서 6 기준)")]
    [Tooltip("사일런트 부츠 지속 시간(초) 및 이속 배율(+20% = 1.2)")]
    [SerializeField] private float silentBootsDuration = 6.0f;
    [SerializeField] private float silentBootsSpeedMultiplier = 1.2f;

    [Tooltip("오버차지 소나 스캔 반경(m) 및 표시 유지 시간(초)")]
    [SerializeField] private float sonarRadius = 25.0f;
    [SerializeField] private float sonarDuration = 3.5f;

    [Tooltip("EMP 펄스 반경(m), 적 침묵 시간(초), AI 드론 정지 시간(초)")]
    [SerializeField] private float empRadius = 8.0f;
    [SerializeField] private float empEnemySilenceDuration = 2.0f;
    [SerializeField] private float empDroneFreezeDuration = 5.0f;

    [Header("시각 연출 및 개발 테스트 편의 옵션")]
    [SerializeField] private float itemHoverHeight = 0.85f;
    [SerializeField] private float itemRotateSpeed = 95f;
    [SerializeField] private float itemBobAmplitude = 0.14f;
    [SerializeField] private float itemBobSpeed = 2.8f;

    [Tooltip("체크 시 방장이 경기 중 F8 키로 즉시 아이템 1개를 테스트 스폰할 수 있습니다.")]
    [SerializeField] private bool enableDebugSpawnKey = true;

    // === 아이템별 고유 강조 색상 ===
    private static readonly Color ColorSilentBoots = new Color(0.22f, 1.0f, 0.35f); // 초록
    private static readonly Color ColorSonar = new Color(1.0f, 0.88f, 0.15f);       // 노랑
    private static readonly Color ColorEmp = new Color(0.15f, 0.68f, 1.0f);         // 파랑

    // 인스펙터 스폰 포인트 누락 시 사용할 외곽 상·하·좌·우 4곳 기본 좌표
    private static readonly Vector3[] DefaultItemSpawnPositions = new Vector3[]
    {
        new Vector3(  0f, 0f,  17f), // 북쪽 외곽
        new Vector3(  0f, 0f, -17f), // 남쪽 외곽
        new Vector3( 17f, 0f,   0f), // 동쪽 외곽
        new Vector3(-17f, 0f,   0f)  // 서쪽 외곽
    };

    // === 네트워크 바닥 아이템 관리 ===
    private readonly Dictionary<int, ActiveGroundItem> groundItems = new Dictionary<int, ActiveGroundItem>();
    private int nextItemId = 1;
    private float masterSpawnTimer = 0f;

    // === 로컬 플레이어 보유 아이템 및 지속효과 상태 ===
    private EchoItemType heldItem = EchoItemType.None;
    private float silentBootsRemaining = 0f;
    private float sonarDisplayRemaining = 0f;
    private float lastPickupRequestTime = -10f;

    // 로컬 전용 오버차지 소나 스캔 마커 목록 및 공유 머티리얼
    private readonly List<SonarMarker> activeSonarMarkers = new List<SonarMarker>();
    private Material sonarMarkerMaterial;

    // 연관 컴포넌트 참조
    private PlayerController localPlayerController;
    private EchoEmitter localEchoEmitter;
    private ChatManager chatManager;
    private bool isSubscribedToGameManager = false;

    public EchoItemType HeldItem => heldItem;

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
        CreateSonarMarkerMaterial();
    }

    private void Start()
    {
        SubscribeGameManagerEvents();
        ResetLocalItemAndBuffs();
    }

    private void Update()
    {
        SubscribeGameManagerEvents();
        EnsureLocalPlayerReferences();

        // 1. 바닥 아이템 회전·부유 애니메이션 및 소나 스캔 마커 추적 갱신
        AnimateGroundItems();
        UpdateSonarMarkers();

        // 2. 본 경기(Playing) 상태가 아니면 스폰·획득·사용 중단
        if (!PhotonNetwork.InRoom ||
            GameManager.Instance == null ||
            GameManager.Instance.CurrentState != GameState.Playing)
        {
            return;
        }

        // 3. [MasterClient 전용] 25초 주기 스폰 및 15초 미획득 자동 소멸 관리
        if (PhotonNetwork.IsMasterClient)
        {
            UpdateMasterItemSpawning();
        }

        // 4. [로컬 플레이어 전용] 바닥 아이템 획득, E키 사용, 지속효과 타이머 갱신
        CheckLocalItemPickup();
        HandleLocalItemUseInput();
        UpdateLocalActiveBuffs();
    }

    private void SubscribeGameManagerEvents()
    {
        if (isSubscribedToGameManager || GameManager.Instance == null)
            return;

        GameManager.Instance.OnGameStateChanged += HandleGameStateChanged;
        isSubscribedToGameManager = true;
    }

    private void EnsureLocalPlayerReferences()
    {
        if (localPlayerController != null && localEchoEmitter != null)
            return;

        GameObject localObj = RoomPlayerSpawner.LocalPlayerObject;
        if (localObj == null) return;

        localPlayerController = localObj.GetComponent<PlayerController>();
        localEchoEmitter = localObj.GetComponent<EchoEmitter>();
    }

    /// <summary>
    /// 경기 상태 전환 시 바닥 아이템, 보유 아이템, 버프 및 소나 마커를 모두 초기화합니다.
    /// </summary>
    private void HandleGameStateChanged(GameState newState)
    {
        ClearAllGroundItemsLocal();
        ResetLocalItemAndBuffs();

        if (newState == GameState.Playing && PhotonNetwork.IsMasterClient)
        {
            nextItemId = 1;
            masterSpawnTimer = firstSpawnDelay; // 첫 아이템은 10초 뒤 등장, 이후 25초 간격
        }
    }

    // =========================================================================
    // [MasterClient 전용] 25초 주기 스폰 · 최대 2개 유지 · 15초 미획득 소멸
    // =========================================================================

    private void UpdateMasterItemSpawning()
    {
        // 1. 15초 내 미획득 아이템 자동 소멸 검사
        List<int> expiredIds = null;
        foreach (var pair in groundItems)
        {
            if (pair.Value != null && Time.time >= pair.Value.DespawnTime)
            {
                if (expiredIds == null) expiredIds = new List<int>();
                expiredIds.Add(pair.Key);
            }
        }

        if (expiredIds != null)
        {
            foreach (int id in expiredIds)
            {
                photonView.RPC(nameof(RPC_RemoveGroundItem), RpcTarget.All, id);
            }
        }

        // 2. 방장 테스트용 즉시 스폰 단축키 (F8)
        if (enableDebugSpawnKey && Input.GetKeyDown(KeyCode.F8))
        {
            if (groundItems.Count < maxActiveItems)
            {
                SpawnRandomItemByMasterClient();
            }
        }

        // 3. 25초 스폰 타이머 (최대 2개 미만일 때만 카운트 진행)
        if (groundItems.Count >= maxActiveItems)
            return;

        masterSpawnTimer -= Time.deltaTime;
        if (masterSpawnTimer <= 0f)
        {
            masterSpawnTimer = spawnInterval;
            SpawnRandomItemByMasterClient();
        }
    }

    /// <summary>
    /// 비어 있는 외곽 스폰 포인트 중 무작위 1곳에 3종 아이템 중 1개를 네트워크 스폰합니다.
    /// </summary>
    private void SpawnRandomItemByMasterClient()
    {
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

        int chosenPoint = emptyIndices[Random.Range(0, emptyIndices.Count)];
        int randomTypeInt = Random.Range(0, 3); // 0: 부츠, 1: 소나, 2: EMP
        Vector3 spawnPos = GetSpawnPointPosition(chosenPoint);
        int itemId = nextItemId++;

        photonView.RPC(nameof(RPC_SpawnGroundItem), RpcTarget.All, itemId, chosenPoint, randomTypeInt, spawnPos);
    }

    // =========================================================================
    // [로컬 플레이어] 바닥 아이템 획득 요청 · E키 발동 · 지속효과 갱신
    // =========================================================================

    /// <summary>
    /// 빈 슬롯 상태에서 바닥 아이템 반경(1.45m)에 닿으면 MasterClient에 획득 승인을 요청합니다.
    /// </summary>
    private void CheckLocalItemPickup()
    {
        if (localPlayerController == null || !localPlayerController.photonView.IsMine) return;
        if (localPlayerController.IsStunned) return;

        // 1개만 보유 가능 (이미 아이템을 들고 있으면 추가 획득 불가)
        if (heldItem != EchoItemType.None) return;
        if (Time.time - lastPickupRequestTime < 0.25f) return;

        Vector3 myPos = localPlayerController.transform.position;
        float sqrRadius = pickupRadius * pickupRadius;

        foreach (var pair in groundItems)
        {
            ActiveGroundItem item = pair.Value;
            if (item == null || item.VisualObject == null) continue;

            Vector3 diff = myPos - item.BasePosition;
            diff.y = 0f;

            if (diff.sqrMagnitude <= sqrRadius)
            {
                lastPickupRequestTime = Time.time;
                photonView.RPC(
                    nameof(RPC_RequestPickupItem),
                    RpcTarget.MasterClient,
                    item.ItemId,
                    PhotonNetwork.LocalPlayer.ActorNumber
                );
                break;
            }
        }
    }

    /// <summary>
    /// E키 입력 시 보유 중인 아이템 1종을 즉시 소모해 효과를 발동합니다.
    /// </summary>
    private void HandleLocalItemUseInput()
    {
        if (heldItem == EchoItemType.None) return;
        if (localPlayerController == null || localPlayerController.IsStunned) return;
        if (IsTypingInInputField()) return;

        if (Input.GetKeyDown(KeyCode.E))
        {
            EchoItemType itemToUse = heldItem;
            heldItem = EchoItemType.None;
            ActivateLocalItemEffect(itemToUse);
        }
    }

    /// <summary>
    /// 선택한 아이템 종류에 맞춰 각각의 고유 효과(부츠 / 소나 / EMP)를 실행합니다.
    /// </summary>
    private void ActivateLocalItemEffect(EchoItemType itemType)
    {
        EnsureLocalPlayerReferences();
        if (localPlayerController == null) return;

        Vector3 myPos = localPlayerController.transform.position;

        switch (itemType)
        {
            case EchoItemType.SilentBoots:
                // 1. 사일런트 부츠: 6.0초간 이속 +20% 및 발자국 음파 완전 차단
                silentBootsRemaining = silentBootsDuration;
                localPlayerController.SetSpeedMultiplier(silentBootsSpeedMultiplier);
                if (localEchoEmitter != null)
                {
                    localEchoEmitter.SetSilentFootsteps(true);
                }

                if (chatManager != null)
                {
                    chatManager.AddSystemMessage("사일런트 부츠 발동! (6초간 이속 +20% · 발자국 음파 차단)");
                }
                break;

            case EchoItemType.OverchargeSonar:
                // 2. 오버차지 소나: 본인 화면에만 25m 전역 스캔 + 3.5초 큐브·적 위치 강제 표시 + AI 어그로
                TriggerOverchargeSonarLocal(myPos);
                break;

            case EchoItemType.EmpPulse:
                // 3. EMP 펄스: 반경 8m 파란 파동 + 주변 적 2초 침묵 + 주변 AI 드론 5초 정지
                TriggerEmpPulse(myPos);
                break;
        }

        RefreshItemHudDisplay();
    }

    /// <summary>
    /// [오버차지 소나] 본인 화면에만 반경 25m 스캔 파동과 3.5초 추적 마커를 생성하고 AI 드론 어그로를 유발합니다.
    /// </summary>
    private void TriggerOverchargeSonarLocal(Vector3 origin)
    {
        sonarDisplayRemaining = sonarDuration;

        // 1) 본인 화면에만 25m 황금색 대형 스캔 파동 발사 (방장 본인이라면 여기서 즉시 AI 드론도 감지됨)
        if (localEchoEmitter != null)
        {
            localEchoEmitter.EmitLocalOnlyEcho(
                origin,
                sonarRadius,
                sonarDuration,
                ColorSonar,
                PhotonNetwork.IsMasterClient
            );
        }

        // 2) 비방장 플레이어가 사용했다면 MasterClient의 AI 드론에도 소나 어그로 좌표를 비가시적으로 전달
        if (!PhotonNetwork.IsMasterClient)
        {
            photonView.RPC(nameof(RPC_AlertDronesFromSonar), RpcTarget.MasterClient, origin);
        }

        // 3) 반경 25m 내 모든 바닥 데이터 큐브 위치에 3.5초 황금빛 스캔 마커 + 로컬 미니 음파 표시
        float sqrRange = sonarRadius * sonarRadius;

        if (CubeManager.Instance != null)
        {
            List<Vector3> cubePositions = CubeManager.Instance.GetActiveGroundCubePositions();
            foreach (Vector3 cubePos in cubePositions)
            {
                Vector3 diff = cubePos - origin;
                diff.y = 0f;
                if (diff.sqrMagnitude <= sqrRange)
                {
                    SpawnSonarMarkerLocal(null, cubePos, sonarDuration);
                    if (localEchoEmitter != null)
                    {
                        localEchoEmitter.EmitLocalOnlyEcho(cubePos, 3.8f, 1.8f, ColorSonar, false);
                    }
                }
            }
        }

        // 4) 반경 25m 내 모든 상대 플레이어 위치에 3.5초 실시간 추적 스캔 마커 표시
        PlayerController[] allPlayers = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController pc in allPlayers)
        {
            if (pc == null || pc == localPlayerController) continue;

            Vector3 diff = pc.transform.position - origin;
            diff.y = 0f;
            if (diff.sqrMagnitude <= sqrRange)
            {
                SpawnSonarMarkerLocal(pc.transform, pc.transform.position, sonarDuration);
                if (localEchoEmitter != null)
                {
                    localEchoEmitter.EmitLocalOnlyEcho(pc.transform.position, 4.0f, 1.8f, ColorSonar, false);
                }
            }
        }

        if (chatManager != null)
        {
            chatManager.AddSystemMessage("오버차지 소나 발동! (3.5초간 25m 내 큐브·적 위치 강제 스캔 / AI 경보 유발)");
        }
    }

    /// <summary>
    /// [EMP 펄스] 모든 클라이언트에 반경 8m 파란 EMP 파동을 쏘고, MasterClient가 적 침묵(2초) 및 드론 정지(5초)를 적용합니다.
    /// </summary>
    private void TriggerEmpPulse(Vector3 origin)
    {
        // 파란색 반경 8m EMP 폭발 이펙트는 모든 플레이어에게 표시 (AI 어그로 미유발)
        if (localEchoEmitter != null)
        {
            localEchoEmitter.EmitNetworkEcho(origin, empRadius, 1.4f, ColorEmp, false);
        }

        // 범위 내 적 플레이어 침묵 및 AI 드론 정지 판정은 MasterClient에 일괄 요청
        photonView.RPC(
            nameof(RPC_ExecuteEmpPulse),
            RpcTarget.MasterClient,
            PhotonNetwork.LocalPlayer.ActorNumber,
            origin
        );
    }

    /// <summary>
    /// 사일런트 부츠(6초) 및 오버차지 소나(3.5초)의 남은 지속 시간을 매 프레임 차감하고 HUD를 갱신합니다.
    /// </summary>
    private void UpdateLocalActiveBuffs()
    {
        bool needHudRefresh = false;

        if (silentBootsRemaining > 0f)
        {
            silentBootsRemaining = Mathf.Max(0f, silentBootsRemaining - Time.deltaTime);
            needHudRefresh = true;

            if (silentBootsRemaining <= 0f)
            {
                if (localPlayerController != null)
                    localPlayerController.SetSpeedMultiplier(1.0f);

                if (localEchoEmitter != null)
                    localEchoEmitter.SetSilentFootsteps(false);
            }
        }

        if (sonarDisplayRemaining > 0f)
        {
            sonarDisplayRemaining = Mathf.Max(0f, sonarDisplayRemaining - Time.deltaTime);
            needHudRefresh = true;
        }

        if (needHudRefresh)
        {
            RefreshItemHudDisplay();
        }
    }

    /// <summary>
    /// 현재 보유 아이템 또는 발동 중인 지속효과를 우하단 HUDManager [E] 슬롯에 반영합니다.
    /// </summary>
    private void RefreshItemHudDisplay()
    {
        if (HUDManager.Instance == null) return;

        // 1. 보유 중인 미사용 아이템이 있으면 우선 표시
        if (heldItem != EchoItemType.None)
        {
            HUDManager.Instance.SetItemSlotUI(
                GetItemDisplayName(heldItem),
                "[E] 사용 가능",
                1.0f,
                GetItemAccentColor(heldItem)
            );
            return;
        }

        // 2. 사일런트 부츠 지속 중 표시
        if (silentBootsRemaining > 0.05f)
        {
            HUDManager.Instance.SetItemSlotUI(
                "사일런트 부츠",
                $"적용 {silentBootsRemaining:F1}s",
                silentBootsRemaining / silentBootsDuration,
                ColorSilentBoots
            );
            return;
        }

        // 3. 오버차지 소나 스캔 지속 중 표시
        if (sonarDisplayRemaining > 0.05f)
        {
            HUDManager.Instance.SetItemSlotUI(
                "오버차지 소나",
                $"스캔 {sonarDisplayRemaining:F1}s",
                sonarDisplayRemaining / sonarDuration,
                ColorSonar
            );
            return;
        }

        // 4. 보유 및 지속효과 모두 없으면 빈 슬롯 초기화
        HUDManager.Instance.ResetItemSlotUI();
    }

    // =========================================================================
    // [네트워크 RPC] MasterClient 승인 및 전체 클라이언트 동기화
    // =========================================================================

    [PunRPC]
    private void RPC_SpawnGroundItem(int itemId, int spawnPointIndex, int itemTypeInt, Vector3 spawnPos)
    {
        if (groundItems.ContainsKey(itemId)) return;

        EchoItemType itemType = (EchoItemType)itemTypeInt;
        Vector3 basePos = new Vector3(spawnPos.x, itemHoverHeight, spawnPos.z);
        GameObject visualObj = null;

        if (itemPrefabs != null && itemTypeInt >= 0 && itemTypeInt < itemPrefabs.Length && itemPrefabs[itemTypeInt] != null)
        {
            visualObj = Instantiate(itemPrefabs[itemTypeInt], basePos, Quaternion.identity);
            visualObj.name = $"Item_{itemType}_{itemId}";
        }
        else
        {
            Debug.LogWarning($"[PlayerItemHandler] itemPrefabs[{itemTypeInt}] 프리팹이 Inspector에 연결되지 않았습니다.");
        }

        groundItems[itemId] = new ActiveGroundItem
        {
            ItemId = itemId,
            SpawnPointIndex = spawnPointIndex,
            ItemType = itemType,
            VisualObject = visualObj,
            BasePosition = basePos,
            DespawnTime = Time.time + uncollectedDespawnSeconds
        };
    }

    [PunRPC]
    private void RPC_RemoveGroundItem(int itemId)
    {
        if (groundItems.TryGetValue(itemId, out ActiveGroundItem item))
        {
            if (item != null && item.VisualObject != null)
            {
                Destroy(item.VisualObject);
            }
            groundItems.Remove(itemId);
        }
    }

    [PunRPC]
    private void RPC_RequestPickupItem(int itemId, int requesterActor)
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

        if (!groundItems.TryGetValue(itemId, out ActiveGroundItem item))
            return;

        photonView.RPC(nameof(RPC_ConfirmPickupItem), RpcTarget.All, itemId, (int)item.ItemType, requesterActor);
    }

    [PunRPC]
    private void RPC_ConfirmPickupItem(int itemId, int itemTypeInt, int pickerActor)
    {
        // 모든 화면에서 바닥 아이템 제거
        RPC_RemoveGroundItem(itemId);

        EchoItemType pickedType = (EchoItemType)itemTypeInt;

        // 획득한 본인 PC에서만 슬롯에 저장하고 HUD 및 알림 갱신
        if (PhotonNetwork.InRoom && PhotonNetwork.LocalPlayer.ActorNumber == pickerActor)
        {
            heldItem = pickedType;
            RefreshItemHudDisplay();

            if (chatManager != null)
            {
                chatManager.AddSystemMessage($"아이템 획득: [{GetItemDisplayName(pickedType)}] — E 키를 눌러 사용하세요!");
            }
        }
    }

    /// <summary>
    /// [MasterClient 수신] 비방장이 오버차지 소나를 발동했을 때, 화면에 보이지 않는 0-발광 신호로 AI 드론 어그로만 전달합니다.
    /// </summary>
    [PunRPC]
    private void RPC_AlertDronesFromSonar(Vector3 sonarOrigin)
    {
        if (!PhotonNetwork.IsMasterClient) return;

        EnsureLocalPlayerReferences();
        if (localEchoEmitter != null)
        {
            // Color.black은 Additive 링과 Point Light에서 밝기 0(완전 비가시)이지만 EchoWave.OnSoundEmitted를 정상 발행합니다.
            localEchoEmitter.EmitLocalOnlyEcho(sonarOrigin, 1.0f, 0.25f, Color.black, true);
        }
    }

    /// <summary>
    /// [MasterClient 수신] EMP 펄스 반경 8m 내의 적 플레이어(2초 침묵)와 AI 경비 드론(5초 정지)을 일괄 판정합니다.
    /// </summary>
    [PunRPC]
    private void RPC_ExecuteEmpPulse(int casterActor, Vector3 empOrigin)
    {
        if (!PhotonNetwork.IsMasterClient) return;
        if (GameManager.Instance == null || GameManager.Instance.CurrentState != GameState.Playing) return;

        float sqrEmpRadius = empRadius * empRadius;
        int affectedEnemies = 0;
        int affectedDrones = 0;

        // 1. 반경 8m 내 시전자를 제외한 모든 적 플레이어에게 2초 음파 침묵 RPC 적용
        PlayerController[] allPlayers = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController pc in allPlayers)
        {
            if (pc == null || pc.photonView == null || pc.photonView.Owner == null) continue;
            if (pc.photonView.Owner.ActorNumber == casterActor) continue;

            Vector3 diff = pc.transform.position - empOrigin;
            diff.y = 0f;
            if (diff.sqrMagnitude <= sqrEmpRadius)
            {
                pc.photonView.RPC(nameof(EchoEmitter.RPC_ApplySilence), RpcTarget.All, empEnemySilenceDuration);
                affectedEnemies++;
            }
        }

        // 2. 반경 8m 내 모든 활성 AI 경비 드론을 5초간 강제 정지
        GuardDroneAI[] allDrones = FindObjectsByType<GuardDroneAI>(FindObjectsSortMode.None);
        foreach (GuardDroneAI drone in allDrones)
        {
            if (drone == null || !drone.IsDroneActive) continue;

            Vector3 diff = drone.transform.position - empOrigin;
            diff.y = 0f;
            if (diff.sqrMagnitude <= sqrEmpRadius)
            {
                drone.RequestEMPFreeze(empDroneFreezeDuration);
                affectedDrones++;
            }
        }

        photonView.RPC(nameof(RPC_NotifyEmpResult), RpcTarget.All, casterActor, affectedEnemies, affectedDrones);
    }

    [PunRPC]
    private void RPC_NotifyEmpResult(int casterActor, int affectedEnemies, int affectedDrones)
    {
        if (chatManager == null) return;

        string casterName = GetNickname(casterActor);
        chatManager.AddSystemMessage(
            $"{casterName} 님이 EMP 펄스 발동! (적 침묵 {affectedEnemies}명 · AI 드론 정지 {affectedDrones}기)"
        );
    }

    // =========================================================================
    // 시각 연출 (바닥 아이템 회전 · 오버차지 소나 스캔 마커) 및 유틸리티
    // =========================================================================

    private void AnimateGroundItems()
    {
        float time = Time.time;
        foreach (var pair in groundItems)
        {
            ActiveGroundItem item = pair.Value;
            if (item == null || item.VisualObject == null) continue;

            Transform tf = item.VisualObject.transform;
            tf.Rotate(Vector3.up, itemRotateSpeed * Time.deltaTime, Space.World);

            float bobY = Mathf.Sin(time * itemBobSpeed + item.ItemId) * itemBobAmplitude;
            tf.position = new Vector3(item.BasePosition.x, item.BasePosition.y + bobY, item.BasePosition.z);
        }
    }

    /// <summary>
    /// 오버차지 소나 발동 시 어둠 속에서도 큐브·적 위치가 선명하게 보이도록 로컬 발광 비콘 기둥을 생성합니다.
    /// </summary>
    private void SpawnSonarMarkerLocal(Transform followTarget, Vector3 initialPos, float duration)
    {
        GameObject beacon = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
        beacon.name = "SonarScanBeacon";

        // 충돌체 제거 (플레이어 이동 방해 금지)
        Collider col = beacon.GetComponent<Collider>();
        if (col != null) Destroy(col);

        beacon.transform.position = new Vector3(initialPos.x, 2.2f, initialPos.z);
        beacon.transform.localScale = new Vector3(0.45f, 2.2f, 0.45f);

        Renderer r = beacon.GetComponent<Renderer>();
        if (r != null && sonarMarkerMaterial != null)
        {
            r.sharedMaterial = sonarMarkerMaterial;
        }

        activeSonarMarkers.Add(new SonarMarker
        {
            MarkerObject = beacon,
            FollowTarget = followTarget,
            FixedPosition = initialPos,
            ExpireTime = Time.time + duration
        });
    }

    private void UpdateSonarMarkers()
    {
        for (int i = activeSonarMarkers.Count - 1; i >= 0; i--)
        {
            SonarMarker marker = activeSonarMarkers[i];
            if (marker == null || marker.MarkerObject == null || Time.time >= marker.ExpireTime)
            {
                if (marker != null && marker.MarkerObject != null)
                {
                    Destroy(marker.MarkerObject);
                }
                activeSonarMarkers.RemoveAt(i);
                continue;
            }

            Vector3 targetPos = (marker.FollowTarget != null) ? marker.FollowTarget.position : marker.FixedPosition;
            marker.MarkerObject.transform.position = new Vector3(targetPos.x, 2.2f, targetPos.z);
        }
    }

    private void CreateSonarMarkerMaterial()
    {
        Shader urpLit = Shader.Find("Universal Render Pipeline/Lit");
        if (urpLit == null) return;

        sonarMarkerMaterial = new Material(urpLit);
        sonarMarkerMaterial.SetColor("_BaseColor", ColorSonar);
        sonarMarkerMaterial.EnableKeyword("_EMISSION");
        sonarMarkerMaterial.SetColor("_EmissionColor", ColorSonar * 3.0f);
    }

    private void ClearAllGroundItemsLocal()
    {
        foreach (var pair in groundItems)
        {
            if (pair.Value != null && pair.Value.VisualObject != null)
            {
                Destroy(pair.Value.VisualObject);
            }
        }
        groundItems.Clear();
    }

    private void ResetLocalItemAndBuffs()
    {
        heldItem = EchoItemType.None;
        silentBootsRemaining = 0f;
        sonarDisplayRemaining = 0f;

        foreach (SonarMarker marker in activeSonarMarkers)
        {
            if (marker != null && marker.MarkerObject != null)
            {
                Destroy(marker.MarkerObject);
            }
        }
        activeSonarMarkers.Clear();

        if (localPlayerController != null)
        {
            localPlayerController.SetSpeedMultiplier(1.0f);
        }

        if (localEchoEmitter != null)
        {
            localEchoEmitter.SetSilentFootsteps(false);
        }

        RefreshItemHudDisplay();
    }

    private bool IsTypingInInputField()
    {
        if (EventSystem.current == null) return false;
        GameObject selected = EventSystem.current.currentSelectedGameObject;
        return selected != null && selected.GetComponent<TMP_InputField>() != null;
    }

    private bool IsSpawnPointOccupied(int pointIndex)
    {
        foreach (var pair in groundItems)
        {
            if (pair.Value != null && pair.Value.SpawnPointIndex == pointIndex)
                return true;
        }
        return false;
    }

    private int GetSpawnPointCount()
    {
        return (itemSpawnPoints != null && itemSpawnPoints.Length > 0)
            ? itemSpawnPoints.Length
            : DefaultItemSpawnPositions.Length;
    }

    private Vector3 GetSpawnPointPosition(int index)
    {
        if (itemSpawnPoints != null && itemSpawnPoints.Length > 0)
        {
            Transform tf = itemSpawnPoints[index % itemSpawnPoints.Length];
            if (tf != null) return tf.position;
        }
        return DefaultItemSpawnPositions[index % DefaultItemSpawnPositions.Length];
    }

    private string GetItemDisplayName(EchoItemType type)
    {
        switch (type)
        {
            case EchoItemType.SilentBoots: return "사일런트 부츠";
            case EchoItemType.OverchargeSonar: return "오버차지 소나";
            case EchoItemType.EmpPulse: return "EMP 펄스";
            default: return "비어 있음";
        }
    }

    private Color GetItemAccentColor(EchoItemType type)
    {
        switch (type)
        {
            case EchoItemType.SilentBoots: return ColorSilentBoots;
            case EchoItemType.OverchargeSonar: return ColorSonar;
            case EchoItemType.EmpPulse: return ColorEmp;
            default: return Color.white;
        }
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

        if (sonarMarkerMaterial != null)
        {
            Destroy(sonarMarkerMaterial);
        }

        if (Instance == this)
        {
            Instance = null;
        }
    }
}