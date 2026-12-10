using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Photon.Pun;
using Photon.Realtime;

/// <summary>
/// [역할] 02_GameScene의 모든 인게임 HUD와 오버레이 UI를 실시간으로 갱신하는 UI 총괄 매니저입니다.
/// 1) 상단 중앙: 게임 상태 배너, 180초(03:00) 타이머, 목표 큐브 안내
/// 2) 좌상단: 참가자별 네온 컬러 점 · 닉네임 · 반납 점수(N/5) · 큐브 보유 표시 스코어보드
/// 3) 우하단: [Space] 펄스, [Shift] 대시, [E] 보유 아이템 슬롯 및 원형 쿨타임(Radial Fill) 오버레이
/// 4) 대기실 오버레이: 방 이름·접속 인원, 방장 전용 [게임 시작] 버튼, 공용 [로비로 나가기] 버튼
/// 5) 결과창(ResultPanel): 우승자 강조, 최종 순위표(반납·강탈), 5초 카운트다운, 복귀/로비 버튼
/// </summary>
public class HUDManager : MonoBehaviourPunCallbacks
{
    public static HUDManager Instance { get; private set; }

    [Header("1. 상단 중앙 HUD (상태 · 타이머 · 목표)")]
    [SerializeField] private TMP_Text stateBannerText;
    [SerializeField] private TMP_Text timerText;
    [SerializeField] private TMP_Text goalText;

    [Header("2. 좌상단 실시간 스코어보드")]
    [SerializeField] private TMP_Text scoreboardText;

    [Header("3. 우하단 스킬 · 아이템 쿨타임 슬롯")]
    [Tooltip("[Space] 수동 펄스 쿨타임 원형 필 이미지 (Image Type: Filled / Radial 360)")]
    [SerializeField] private Image pulseCooldownFill;
    [SerializeField] private TMP_Text pulseStatusText;

    [Tooltip("[Shift] 대시 쿨타임 원형 필 이미지 (Image Type: Filled / Radial 360)")]
    [SerializeField] private Image dashCooldownFill;
    [SerializeField] private TMP_Text dashStatusText;

    [Tooltip("[E] 보유 아이템 슬롯 (M6 PlayerItemHandler 연동)")]
    [SerializeField] private Image itemSlotFill;
    [SerializeField] private TMP_Text itemNameText;
    [SerializeField] private TMP_Text itemStatusText;

    [Header("4. 대기실 전용 오버레이")]
    [SerializeField] private GameObject waitingOverlayRoot;
    [SerializeField] private TMP_Text waitingRoomInfoText;
    [SerializeField] private TMP_Text waitingGuideText;
    [SerializeField] private Button startGameButton;
    [Tooltip("대기 광장에서 방장·비방장 모두 01_LobbyScene으로 복귀할 수 있는 버튼")]
    [SerializeField] private Button waitingLeaveButton;

    [Header("5. 결과창 패널")]
    [SerializeField] private GameObject resultPanelRoot;
    [SerializeField] private TMP_Text resultWinnerText;
    [SerializeField] private TMP_Text resultStandingsText;
    [SerializeField] private TMP_Text resultCountdownText;
    [SerializeField] private Button returnToWaitingButton;
    [SerializeField] private Button leaveToLobbyButton;

    // === 내부 참조 및 네트워크 상태 변화 감지용 캐시 ===
    private PlayerController localPlayerController;
    private EchoEmitter localEchoEmitter;
    private bool isSubscribedToGameManager = false;

    // 비방장 씬 동기화 직후 PhotonNetwork.InRoom / PlayerCount / IsMasterClient 변화를 즉시 포착하기 위한 캐시
    private bool lastSyncedInRoom = false;
    private int lastSyncedPlayerCount = -1;
    private bool lastSyncedIsMaster = false;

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
    }

    private void Start()
    {
        BindButtons();
        ResetItemSlotUI();

        // 비방장이 방 동기화를 끝내기 전 찰나에 [게임 시작] 버튼이 잘못 노출되지 않도록 기본 숨김 처리
        if (startGameButton != null)
        {
            startGameButton.gameObject.SetActive(false);
        }

        SubscribeGameManagerEvents();
        RefreshAllUIImmediate();
    }

    private void Update()
    {
        // 1. GameManager가 늦게 초기화되는 경우를 대비해 안전 구독
        SubscribeGameManagerEvents();

        // 2. 씬 전환 직후 방 입장 상태·접속 인원·방장 권한이 확정되면 대기실 UI와 스코어보드를 즉시 갱신
        SyncNetworkRoomStateIfChanged();

        // 3. 우하단 [Space] 펄스 · [Shift] 대시 원형 쿨타임 실시간 갱신
        UpdateSkillCooldownSlots();

        // 4. 결과창 표시 중 5초 자동 복귀 카운트다운 갱신
        if (GameManager.Instance != null && GameManager.Instance.CurrentState == GameState.Result)
        {
            UpdateResultCountdownText();
        }
    }

    /// <summary>
    /// Photon 방 입장 완료, 인원 증감, 방장 여부 변화가 감지되면 즉시 대기실 오버레이와 스코어보드를 다시 그립니다.
    /// </summary>
    private void SyncNetworkRoomStateIfChanged()
    {
        bool inRoom = PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null;
        int playerCount = inRoom ? PhotonNetwork.CurrentRoom.PlayerCount : -1;
        bool isMaster = inRoom && PhotonNetwork.IsMasterClient;

        if (inRoom != lastSyncedInRoom || playerCount != lastSyncedPlayerCount || isMaster != lastSyncedIsMaster)
        {
            lastSyncedInRoom = inRoom;
            lastSyncedPlayerCount = playerCount;
            lastSyncedIsMaster = isMaster;

            RefreshWaitingRoomOverlay();
            RefreshScoreboard();
        }
    }

    /// <summary>
    /// 대기실 및 결과창의 모든 버튼 클릭 이벤트를 코드에서 자동 연결합니다.
    /// </summary>
    private void BindButtons()
    {
        if (startGameButton != null)
        {
            startGameButton.onClick.RemoveAllListeners();
            startGameButton.onClick.AddListener(() =>
            {
                if (GameManager.Instance != null)
                    GameManager.Instance.RequestStartGame();
            });
        }

        // 대기 광장 [로비로 나가기] 버튼 클릭 시 방을 나가고 01_LobbyScene으로 복귀
        if (waitingLeaveButton != null)
        {
            waitingLeaveButton.onClick.RemoveAllListeners();
            waitingLeaveButton.onClick.AddListener(() =>
            {
                if (GameManager.Instance != null)
                {
                    waitingLeaveButton.interactable = false; // 중복 클릭 방지
                    GameManager.Instance.LeaveRoomToLobby();
                }
            });
        }

        if (returnToWaitingButton != null)
        {
            returnToWaitingButton.onClick.RemoveAllListeners();
            returnToWaitingButton.onClick.AddListener(() =>
            {
                if (GameManager.Instance != null)
                    GameManager.Instance.RequestReturnToWaitingRoom();
            });
        }

        if (leaveToLobbyButton != null)
        {
            leaveToLobbyButton.onClick.RemoveAllListeners();
            leaveToLobbyButton.onClick.AddListener(() =>
            {
                if (GameManager.Instance != null)
                {
                    leaveToLobbyButton.interactable = false; // 중복 클릭 방지
                    GameManager.Instance.LeaveRoomToLobby();
                }
            });
        }
    }

    /// <summary>
    /// GameManager의 상태·타이머·점수·종료 이벤트를 1회 구독합니다.
    /// </summary>
    private void SubscribeGameManagerEvents()
    {
        if (isSubscribedToGameManager || GameManager.Instance == null)
            return;

        GameManager.Instance.OnGameStateChanged += HandleGameStateChanged;
        GameManager.Instance.OnTimerUpdated += HandleTimerUpdated;
        GameManager.Instance.OnScoresUpdated += RefreshScoreboard;
        GameManager.Instance.OnMatchEnded += HandleMatchEnded;
        isSubscribedToGameManager = true;

        RefreshAllUIImmediate();
    }

    /// <summary>
    /// 현재 GameManager 상태를 기준으로 모든 HUD 패널을 즉시 동기화합니다.
    /// </summary>
    private void RefreshAllUIImmediate()
    {
        if (GameManager.Instance == null) return;

        if (goalText != null)
        {
            goalText.text = $"목표: 데이터 큐브 {GameManager.Instance.TargetWinScore}개 반납";
        }

        HandleGameStateChanged(GameManager.Instance.CurrentState);
        HandleTimerUpdated(GameManager.Instance.RemainingTime);
        RefreshScoreboard();
    }

    // =========================================================================
    // 1. 상단 배너 · 타이머 · 상태별 패널 표시 전환
    // =========================================================================

    private void HandleGameStateChanged(GameState newState)
    {
        // 상단 상태 배너 텍스트 및 색상 갱신
        if (stateBannerText != null)
        {
            switch (newState)
            {
                case GameState.WaitingRoom:
                    stateBannerText.text = "3D 네온 대기 광장";
                    stateBannerText.color = new Color(0.45f, 0.92f, 1.0f);
                    break;
                case GameState.Playing:
                    stateBannerText.text = "경기 진행 중";
                    stateBannerText.color = new Color(1.0f, 0.84f, 0.2f);
                    break;
                case GameState.Result:
                    stateBannerText.text = "경기 종료 · 결과 정산";
                    stateBannerText.color = new Color(0.3f, 1.0f, 0.45f);
                    break;
            }
        }

        // 대기실 오버레이는 WaitingRoom 상태에서만 표시
        if (waitingOverlayRoot != null)
        {
            waitingOverlayRoot.SetActive(newState == GameState.WaitingRoom);
        }

        // 결과창은 Result 상태에서만 표시
        if (resultPanelRoot != null)
        {
            resultPanelRoot.SetActive(newState == GameState.Result);
        }

        // 경기 시작 또는 대기실 복귀 시 아이템 슬롯 표시 초기화
        if (newState != GameState.Playing)
        {
            ResetItemSlotUI();
        }

        RefreshWaitingRoomOverlay();
        RefreshScoreboard();
    }

    /// <summary>
    /// 남은 시간(초)을 MM:SS 형식으로 표시하며, 종료 30초 미만일 때 붉은색으로 강조합니다.
    /// </summary>
    private void HandleTimerUpdated(float secondsRemaining)
    {
        if (timerText == null) return;

        int totalSeconds = Mathf.CeilToInt(Mathf.Max(0f, secondsRemaining));
        int minutes = totalSeconds / 60;
        int seconds = totalSeconds % 60;
        timerText.text = $"{minutes:00}:{seconds:00}";

        bool isUrgent = GameManager.Instance != null &&
                        GameManager.Instance.CurrentState == GameState.Playing &&
                        totalSeconds <= 30;

        timerText.color = isUrgent ? new Color(1.0f, 0.35f, 0.35f) : Color.white;
    }

    // =========================================================================
    // 2. 좌상단 실시간 스코어보드
    // =========================================================================

    /// <summary>
    /// 참가자별 네온 컬러 점(●), 닉네임, 반납 점수(N/5), 큐브 소지 여부를 실시간 갱신합니다.
    /// </summary>
    private void RefreshScoreboard()
    {
        if (scoreboardText == null || GameManager.Instance == null || !PhotonNetwork.InRoom)
            return;

        List<PlayerMatchResult> standings = GameManager.Instance.BuildSortedStandings();
        int targetScore = GameManager.Instance.TargetWinScore;
        int localActor = PhotonNetwork.LocalPlayer.ActorNumber;

        StringBuilder sb = new StringBuilder();
        sb.AppendLine("<color=#7CE8FF><b>실시간 스코어보드</b></color>");

        for (int i = 0; i < standings.Count; i++)
        {
            PlayerMatchResult entry = standings[i];
            string hex = ColorUtility.ToHtmlStringRGB(entry.NeonColor);
            string meTag = (entry.ActorNumber == localActor) ? " <color=#99B2CC>(나)</color>" : "";
            string cubeBadge = entry.IsHoldingCube ? " <color=#FFD000><b>[큐브]</b></color>" : "";

            sb.AppendLine(
                $"<color=#{hex}>●</color> {entry.Nickname}{meTag}   <b>{entry.Score} / {targetScore}</b>{cubeBadge}"
            );
        }

        scoreboardText.text = sb.ToString().TrimEnd();
    }

    // =========================================================================
    // 3. 우하단 스킬 · 아이템 쿨타임 슬롯 (Radial Fill)
    // =========================================================================

    private void UpdateSkillCooldownSlots()
    {
        EnsureLocalPlayerReferences();

        // [Space] 수동 펄스 슬롯 갱신
        if (localEchoEmitter != null)
        {
            float pulseRemain = localEchoEmitter.PulseCooldownRemaining;
            float pulseMax = Mathf.Max(0.01f, localEchoEmitter.PulseCooldownDuration);

            if (pulseCooldownFill != null)
            {
                pulseCooldownFill.fillAmount = localEchoEmitter.IsSilenced ? 1f : Mathf.Clamp01(pulseRemain / pulseMax);
            }

            if (pulseStatusText != null)
            {
                if (localEchoEmitter.IsSilenced)
                    pulseStatusText.text = "<color=#FF5555>EMP 침묵</color>";
                else if (pulseRemain > 0.05f)
                    pulseStatusText.text = $"{pulseRemain:F1}s";
                else
                    pulseStatusText.text = "<color=#66FFCC>준비</color>";
            }
        }

        // [Shift] 대시 슬롯 갱신
        if (localPlayerController != null)
        {
            float dashRemain = localPlayerController.DashCooldownRemaining;
            float dashMax = Mathf.Max(0.01f, localPlayerController.DashCooldownDuration);

            if (dashCooldownFill != null)
            {
                dashCooldownFill.fillAmount = localPlayerController.IsStunned ? 1f : Mathf.Clamp01(dashRemain / dashMax);
            }

            if (dashStatusText != null)
            {
                if (localPlayerController.IsStunned)
                    dashStatusText.text = "<color=#FF5555>스턴</color>";
                else if (dashRemain > 0.05f)
                    dashStatusText.text = $"{dashRemain:F1}s";
                else
                    dashStatusText.text = "<color=#66FFCC>준비</color>";
            }
        }
    }

    /// <summary>
    /// [M6 PlayerItemHandler 연동용 공개 함수]
    /// 보유 중인 아이템 이름, 상태 문구, 지속 효과 잔여 게이지(0~1)를 우하단 [E] 슬롯에 반영합니다.
    /// </summary>
    public void SetItemSlotUI(string itemName, string statusLabel, float fillAmount01, Color accentColor)
    {
        if (itemNameText != null)
        {
            itemNameText.text = itemName;
            itemNameText.color = accentColor;
        }

        if (itemStatusText != null)
        {
            itemStatusText.text = statusLabel;
        }

        if (itemSlotFill != null)
        {
            itemSlotFill.fillAmount = Mathf.Clamp01(fillAmount01);
            itemSlotFill.color = new Color(accentColor.r, accentColor.g, accentColor.b, 0.45f);
        }
    }

    /// <summary>
    /// [E] 아이템 슬롯을 기본 비어 있는 상태로 초기화합니다.
    /// </summary>
    public void ResetItemSlotUI()
    {
        SetItemSlotUI("비어 있음", "[E] 미보유", 0f, new Color(0.65f, 0.72f, 0.85f));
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

    // =========================================================================
    // 4. 대기실 오버레이 (방장 전용 [게임 시작] · 공용 [로비로 나가기] · 현재 인원)
    // =========================================================================

    private void RefreshWaitingRoomOverlay()
    {
        if (!PhotonNetwork.InRoom || PhotonNetwork.CurrentRoom == null || GameManager.Instance == null)
        {
            // 아직 방 정보 동기화 중이면 버튼을 숨기고 대기 문구를 표시
            if (startGameButton != null)
                startGameButton.gameObject.SetActive(false);

            if (waitingLeaveButton != null)
                waitingLeaveButton.interactable = false;

            if (waitingRoomInfoText != null)
                waitingRoomInfoText.text = "방 정보 동기화 중...";

            return;
        }

        int currentPlayers = PhotonNetwork.CurrentRoom.PlayerCount;
        int maxPlayers = PhotonNetwork.CurrentRoom.MaxPlayers;
        string roomName = PhotonNetwork.CurrentRoom.Name;

        if (waitingRoomInfoText != null)
        {
            waitingRoomInfoText.text = $"방 이름: {roomName}   |   접속 인원: {currentPlayers} / {maxPlayers}";
        }

        bool isMaster = PhotonNetwork.IsMasterClient;
        bool canStart = GameManager.Instance.CanStartGame();

        if (startGameButton != null)
        {
            // 기획서 7.2: 방장(MasterClient)에게만 [게임 시작] 버튼 표시
            startGameButton.gameObject.SetActive(isMaster);
            startGameButton.interactable = canStart;
        }

        // 대기 광장 [로비로 나가기] 버튼은 방장·비방장 모두 항시 사용 가능
        if (waitingLeaveButton != null)
        {
            waitingLeaveButton.gameObject.SetActive(true);
            waitingLeaveButton.interactable = true;

            // 비방장 화면에서는 [게임 시작] 버튼이 숨겨지므로 [로비로 나가기]를 중앙(X=0)에 정렬
            RectTransform leaveRect = waitingLeaveButton.GetComponent<RectTransform>();
            if (leaveRect != null)
            {
                Vector2 pos = leaveRect.anchoredPosition;
                pos.x = isMaster ? 145f : 0f;
                leaveRect.anchoredPosition = pos;
            }
        }

        if (waitingGuideText != null)
        {
            if (isMaster)
            {
                waitingGuideText.text = canStart
                    ? "이동·채팅·음파를 자유롭게 테스트한 뒤 [게임 시작]을 누르세요."
                    : $"최소 {GameManager.Instance.MinPlayersToStart}명 이상 접속하면 경기를 시작할 수 있습니다.";
            }
            else
            {
                waitingGuideText.text = "방장(MasterClient)이 [게임 시작]을 누를 때까지 대기 중...";
            }
        }
    }

    // =========================================================================
    // 5. 결과창 패널 (우승자 · 순위표 · 5초 자동 복귀 카운트다운)
    // =========================================================================

    private void HandleMatchEnded(List<PlayerMatchResult> results)
    {
        if (results == null || results.Count == 0) return;

        // 1. 우승자 강조 텍스트 구성 (단독 우승 / 공동 우승 자동 처리)
        List<string> winnerNames = new List<string>();
        Color highlightColor = Color.cyan;

        for (int i = 0; i < results.Count; i++)
        {
            if (results[i].IsWinner)
            {
                if (winnerNames.Count == 0) highlightColor = results[i].NeonColor;
                winnerNames.Add(results[i].Nickname);
            }
        }

        if (resultWinnerText != null)
        {
            string winnerHex = ColorUtility.ToHtmlStringRGB(highlightColor);
            if (winnerNames.Count == 1)
            {
                resultWinnerText.text = $"우승: <color=#{winnerHex}><b>{winnerNames[0]}</b></color>";
            }
            else
            {
                resultWinnerText.text = $"공동 우승: <color=#{winnerHex}><b>{string.Join(", ", winnerNames)}</b></color>";
            }
        }

        // 2. 최종 순위표 (순위 · 닉네임 · 반납 큐브 수 · 대시 강탈 횟수)
        if (resultStandingsText != null)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < results.Count; i++)
            {
                PlayerMatchResult r = results[i];
                string hex = ColorUtility.ToHtmlStringRGB(r.NeonColor);
                string cubeTag = r.IsHoldingCube ? " (큐브 보유)" : "";
                sb.AppendLine(
                    $"<b>{r.Rank}위</b>   <color=#{hex}>● {r.Nickname}</color>{cubeTag}   |   반납 <b>{r.Score}</b>개   |   강탈 <b>{r.Steals}</b>회"
                );
            }
            resultStandingsText.text = sb.ToString().TrimEnd();
        }

        // 3. [대기 광장으로 복귀] 버튼은 방장에게만 활성화, [로비로 나가기] 버튼 활성화 보장
        if (returnToWaitingButton != null)
        {
            returnToWaitingButton.gameObject.SetActive(PhotonNetwork.IsMasterClient);
        }

        if (leaveToLobbyButton != null)
        {
            leaveToLobbyButton.interactable = true;
        }

        UpdateResultCountdownText();
    }

    private void UpdateResultCountdownText()
    {
        if (resultCountdownText == null || GameManager.Instance == null) return;

        int sec = Mathf.CeilToInt(GameManager.Instance.ResultCountdownRemaining);
        resultCountdownText.text = $"{sec}초 후 대기 광장으로 자동 복귀합니다...";
    }

    // =========================================================================
    // Photon 네트워크 입장·퇴장·방장 위임 콜백 (대기실 UI 즉시 갱신)
    // =========================================================================

    public override void OnJoinedRoom()
    {
        RefreshWaitingRoomOverlay();
        RefreshScoreboard();
    }

    public override void OnPlayerEnteredRoom(Player newPlayer)
    {
        RefreshWaitingRoomOverlay();
        RefreshScoreboard();
    }

    public override void OnPlayerLeftRoom(Player otherPlayer)
    {
        RefreshWaitingRoomOverlay();
        RefreshScoreboard();
    }

    public override void OnMasterClientSwitched(Player newMasterClient)
    {
        // 기존 방장이 나가 방장이 바뀌었을 때 새 방장 화면에 즉시 [게임 시작]/[복귀] 버튼 표시
        RefreshWaitingRoomOverlay();

        if (returnToWaitingButton != null && GameManager.Instance != null && GameManager.Instance.CurrentState == GameState.Result)
        {
            returnToWaitingButton.gameObject.SetActive(PhotonNetwork.IsMasterClient);
        }
    }

    private void OnDestroy()
    {
        if (GameManager.Instance != null && isSubscribedToGameManager)
        {
            GameManager.Instance.OnGameStateChanged -= HandleGameStateChanged;
            GameManager.Instance.OnTimerUpdated -= HandleTimerUpdated;
            GameManager.Instance.OnScoresUpdated -= RefreshScoreboard;
            GameManager.Instance.OnMatchEnded -= HandleMatchEnded;
        }

        if (Instance == this)
        {
            Instance = null;
        }
    }
}