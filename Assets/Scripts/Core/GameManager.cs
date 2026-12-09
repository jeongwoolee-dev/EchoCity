using System;
using System.Collections.Generic;
using UnityEngine;
using Photon.Pun;
using Photon.Realtime;
using Hashtable = ExitGames.Client.Photon.Hashtable; // System.Collections.Hashtable 충돌 방지

/// <summary>
/// 에코 시티의 전체 경기 흐름을 정의하는 3단계 상태 머신입니다. (기획서 3.1 기준)
/// </summary>
public enum GameState
{
    WaitingRoom = 0, // 3D 네온 대기 광장 (밝은 조명, 자유 이동·채팅·음파 테스트)
    Playing = 1,     // 본 경기 진행 중 (암전 조명, 180초 제한, 큐브 쟁탈 및 AI 드론 활성)
    Result = 2       // 경기 결과 정산 (우승자·전적 표시 후 대기 광장 복귀)
}

/// <summary>
/// 결과창(HUDManager) 및 전적 저장(RankStorage)에 전달할 플레이어별 최종 경기 기록입니다.
/// </summary>
public class PlayerMatchResult
{
    public int ActorNumber;
    public string Nickname;
    public Color NeonColor;
    public int Score;          // 포털 반납 점수
    public int Steals;         // 대시 강탈 횟수
    public bool IsHoldingCube; // 종료 시점 큐브 보유 여부 (동점자 1순위 판정용)
    public int Rank;           // 최종 순위 (공동 우승 시 모두 1위)
    public bool IsWinner;      // 우승 여부
}

/// <summary>
/// [역할] 방장(MasterClient) 단일 권한으로 경기 상태, 180초 타이머, 참가자별 점수·강탈 수,
/// 5점 선승 및 동점자(큐브 보유 → 강탈 수 → 공동 우승) 판정을 계산하고,
/// Room.CustomProperties와 PhotonView.RPC를 통해 모든 클라이언트와 동기화하는 핵심 매니저입니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
public class GameManager : MonoBehaviourPunCallbacks
{
    // === Room.CustomProperties 동기화용 키 상수 ===
    private const string ROOM_PROP_STATE = "EchoGameState";
    private const string ROOM_PROP_END_TIME = "EchoRoundEndTime";

    /// <summary>
    /// 씬 내 타 스크립트(CubeManager, PortalZone, HUDManager, GuardDroneAI)에서 빠르게 접근하기 위한 싱글톤 참조
    /// </summary>
    public static GameManager Instance { get; private set; }

    [Header("경기 규칙 수치 (기획서 3.1 · 3.4 기준)")]
    [Tooltip("1라운드 제한 시간 (초, 기본 180초 = 3분)")]
    [SerializeField] private float roundDuration = 180.0f;

    [Tooltip("즉시 승리를 달성하기 위한 목표 데이터 큐브 반납 수")]
    [SerializeField] private int targetWinScore = 5;

    [Tooltip("정상 경기 시작에 필요한 최소 인원 (기획서 기준 2인)")]
    [SerializeField] private int minPlayersToStart = 2;

    [Tooltip("1인 단독 개발/디버깅 시 혼자서도 경기를 시작할 수 있도록 허용")]
    [SerializeField] private bool allowSoloDebugStart = true;

    [Tooltip("결과창에서 자동으로 대기 광장으로 복귀할지 여부 및 카운트다운 시간(초)")]
    [SerializeField] private bool autoReturnToWaitingRoom = true;
    [SerializeField] private float resultReturnCountdown = 5.0f;

    [Header("조명 전환 연출 (기획서 5.1 · 8.1 기준)")]
    [Tooltip("씬의 Directional Light를 드래그 연결 (비우면 자동 탐색)")]
    [SerializeField] private Light mainDirectionalLight;

    [Tooltip("대기 광장 조명 밝기")]
    [SerializeField] private float waitingLightIntensity = 1.0f;

    [Tooltip("본 경기 암전 조명 밝기 (기획서 기준 0.05 이하)")]
    [SerializeField] private float playingLightIntensity = 0.05f;

    [Tooltip("결과 정산 화면 조명 밝기")]
    [SerializeField] private float resultLightIntensity = 0.55f;

    [Header("개발 단계 테스트 단축키 (방장 전용)")]
    [Tooltip("체크 시 방장이 F9(경기 시작), F10(대기 광장 복귀) 키로 HUD 완성 전에도 상태 전환 테스트 가능")]
    [SerializeField] private bool enableDebugHotkeys = true;

    // === 외부 시스템(HUDManager, CubeManager, GuardDroneAI, RankStorage) 구독용 이벤트 ===
    public event Action<GameState> OnGameStateChanged;
    public event Action<float> OnTimerUpdated;
    public event Action OnScoresUpdated;
    public event Action<List<PlayerMatchResult>> OnMatchEnded;

    // === 내부 동기화 상태 변수 ===
    private GameState currentState = GameState.WaitingRoom;
    private float remainingTime = 180.0f;
    private float resultCountdownTimer = 0f;
    private double syncedRoundEndNetworkTime = 0d;

    // 참가자별 점수, 대시 강탈 횟수, 현재 큐브 보유 여부 (ActorNumber 기준)
    private readonly Dictionary<int, int> scoreByActor = new Dictionary<int, int>();
    private readonly Dictionary<int, int> stealsByActor = new Dictionary<int, int>();
    private readonly HashSet<int> cubeHolderActors = new HashSet<int>();
    private List<PlayerMatchResult> lastMatchResults = new List<PlayerMatchResult>();

    // 타 스크립트 참조 캐시
    private ChatManager chatManager;
    private RoomPlayerSpawner playerSpawner;
    private float timerSyncBroadcastAccum = 0f;

    // === 공개 읽기 전용 프로퍼티 ===
    public GameState CurrentState => currentState;
    public float RemainingTime => Mathf.Max(0f, remainingTime);
    public float ResultCountdownRemaining => Mathf.Max(0f, resultCountdownTimer);
    public int TargetWinScore => targetWinScore;
    public int MinPlayersToStart => minPlayersToStart;
    public bool AllowSoloDebugStart => allowSoloDebugStart;
    public IReadOnlyList<PlayerMatchResult> LastMatchResults => lastMatchResults;

    /// <summary>
    /// 에디터 Play 재시작 시 이전 정적 참조가 남지 않도록 초기화합니다.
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

        // Unity 6 표준 API(FindFirstObjectByType)로 씬 내 연관 매니저 자동 확보
        chatManager = FindFirstObjectByType<ChatManager>();
        playerSpawner = FindFirstObjectByType<RoomPlayerSpawner>();

        if (mainDirectionalLight == null)
        {
            Light[] lights = FindObjectsByType<Light>(FindObjectsSortMode.None);
            foreach (Light l in lights)
            {
                if (l.type == LightType.Directional)
                {
                    mainDirectionalLight = l;
                    break;
                }
            }
        }
    }

    private void Start()
    {
        remainingTime = roundDuration;
        EnsureAllCurrentPlayersRegistered();

        // 이미 진행 중인 방의 Room.CustomProperties가 있다면 해당 상태에 맞춰 즉시 동기화
        if (PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom.CustomProperties.TryGetValue(ROOM_PROP_STATE, out object stateObj))
        {
            GameState roomState = (GameState)(int)stateObj;
            float syncedRemaining = roundDuration;

            if (roomState == GameState.Playing &&
                PhotonNetwork.CurrentRoom.CustomProperties.TryGetValue(ROOM_PROP_END_TIME, out object endTimeObj))
            {
                syncedRoundEndNetworkTime = (double)endTimeObj;
                syncedRemaining = Mathf.Clamp((float)(syncedRoundEndNetworkTime - PhotonNetwork.Time), 0f, roundDuration);
            }

            ApplyLocalState(roomState, syncedRemaining, false);
        }
        else
        {
            // 최초 입장 시 밝은 3D 네온 대기 광장(WaitingRoom)으로 시작
            ApplyLocalState(GameState.WaitingRoom, roundDuration, false);

            if (PhotonNetwork.InRoom && PhotonNetwork.IsMasterClient)
            {
                UpdateRoomStateProperties(GameState.WaitingRoom, 0d);
            }
        }
    }

    private void Update()
    {
        if (!PhotonNetwork.InRoom) return;

        // 개발 중 편의용 방장 테스트 단축키 (F9: 경기 시작 / F10: 대기 광장 복귀)
        if (enableDebugHotkeys && PhotonNetwork.IsMasterClient)
        {
            if (Input.GetKeyDown(KeyCode.F9) && currentState == GameState.WaitingRoom)
            {
                RequestStartGame();
            }
            else if (Input.GetKeyDown(KeyCode.F10) && currentState != GameState.WaitingRoom)
            {
                RequestReturnToWaitingRoom();
            }
        }

        // 상태별 타이머 업데이트
        if (currentState == GameState.Playing)
        {
            UpdatePlayingTimer();
        }
        else if (currentState == GameState.Result)
        {
            UpdateResultCountdown();
        }
    }

    /// <summary>
    /// 본 경기 중 180초 제한 시간을 차감하고, 방장(MasterClient)이 주기적 보정 및 시간 종료 판정을 수행합니다.
    /// </summary>
    private void UpdatePlayingTimer()
    {
        if (syncedRoundEndNetworkTime > 0d)
        {
            // 모든 클라이언트가 Photon 서버 공통 시계(PhotonNetwork.Time) 기준으로 오차 없이 남은 시간 계산
            remainingTime = Mathf.Max(0f, (float)(syncedRoundEndNetworkTime - PhotonNetwork.Time));
        }
        else
        {
            remainingTime = Mathf.Max(0f, remainingTime - Time.deltaTime);
        }

        OnTimerUpdated?.Invoke(remainingTime);

        if (!PhotonNetwork.IsMasterClient) return;

        // 5초마다 타이머 미세 보정 브로드캐스트
        timerSyncBroadcastAccum += Time.deltaTime;
        if (timerSyncBroadcastAccum >= 5.0f)
        {
            timerSyncBroadcastAccum = 0f;
            photonView.RPC(nameof(RPC_SyncTimer), RpcTarget.Others, remainingTime, syncedRoundEndNetworkTime);
        }

        // 180초 종료 시 방장 단독으로 최종 승패 정산 시작
        if (remainingTime <= 0f)
        {
            EndMatchByMasterClient("제한 시간 3분이 종료되었습니다!");
        }
    }

    /// <summary>
    /// 결과 정산 후 5초 카운트다운이 끝나면 방장이 자동으로 대기 광장 복귀를 실행합니다.
    /// </summary>
    private void UpdateResultCountdown()
    {
        if (!autoReturnToWaitingRoom) return;

        resultCountdownTimer = Mathf.Max(0f, resultCountdownTimer - Time.deltaTime);

        if (PhotonNetwork.IsMasterClient && resultCountdownTimer <= 0f)
        {
            RequestReturnToWaitingRoom();
        }
    }

    // =========================================================================
    // 경기 시작 · 복귀 · 로비 퇴장 요청 (UI 버튼 및 방장 제어)
    // =========================================================================

    /// <summary>
    /// 현재 인원 조건으로 경기를 시작할 수 있는지 여부를 반환합니다.
    /// </summary>
    public bool CanStartGame()
    {
        if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMasterClient) return false;
        if (currentState != GameState.WaitingRoom) return false;

        int requiredPlayers = allowSoloDebugStart ? 1 : minPlayersToStart;
        return PhotonNetwork.CurrentRoom.PlayerCount >= requiredPlayers;
    }

    /// <summary>
    /// [방장 전용] 대기 광장에서 [게임 시작] 버튼을 눌렀을 때 경기를 시작합니다.
    /// </summary>
    public void RequestStartGame()
    {
        if (!CanStartGame())
        {
            Debug.LogWarning("[GameManager] 경기 시작 조건(방장 권한 또는 최소 인원)이 충족되지 않았습니다.");
            return;
        }

        // 1. 방장 측 점수·강탈·큐브 보유 기록 초기화
        ResetAllPlayerStatsInternal();

        // 2. Photon 공통 시계 기준으로 180초 뒤 종료 시각 계산 및 Room.CustomProperties 기록
        double endNetworkTime = PhotonNetwork.Time + roundDuration;
        UpdateRoomStateProperties(GameState.Playing, endNetworkTime);

        // 3. 모든 참가자에게 경기 시작 + 암전 + 스폰 위치 재배치 RPC 브로드캐스트
        photonView.RPC(nameof(RPC_StartMatch), RpcTarget.All, roundDuration, endNetworkTime);
    }

    /// <summary>
    /// [방장 전용] 결과창(또는 경기 중)에서 모든 참가자를 밝은 대기 광장으로 복귀시킵니다.
    /// </summary>
    public void RequestReturnToWaitingRoom()
    {
        if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMasterClient) return;

        ResetAllPlayerStatsInternal();
        UpdateRoomStateProperties(GameState.WaitingRoom, 0d);
        photonView.RPC(nameof(RPC_ReturnToWaitingRoom), RpcTarget.All);
    }

    /// <summary>
    /// [로컬 전용] 현재 방을 나가 로비 씬(01_LobbyScene)으로 돌아갑니다.
    /// </summary>
    public void LeaveRoomToLobby()
    {
        if (PhotonNetwork.InRoom)
        {
            PhotonNetwork.LeaveRoom();
        }
    }

    // =========================================================================
    // 점수 · 강탈 횟수 · 큐브 보유 상태 갱신 (M5-2 CubeManager / M5-3 PortalZone 연동)
    // =========================================================================

    /// <summary>
    /// [MasterClient 전용] 중앙 포털 반납 완료 시 호출되어 점수를 올리고 5점 선승 여부를 즉시 판정합니다.
    /// </summary>
    public void AddScoreByMasterClient(int actorNumber, int points = 1)
    {
        if (!PhotonNetwork.IsMasterClient || currentState != GameState.Playing)
            return;

        if (!scoreByActor.ContainsKey(actorNumber))
            scoreByActor[actorNumber] = 0;

        scoreByActor[actorNumber] += points;
        cubeHolderActors.Remove(actorNumber);

        // 변경된 점수와 강탈 횟수를 모든 클라이언트에 즉시 동기화
        BroadcastAllStatsFromMaster();

        // 기획서 3.4: 5개 먼저 반납한 플레이어 즉시 우승
        if (scoreByActor[actorNumber] >= targetWinScore)
        {
            string winnerName = GetPlayerNickname(actorNumber);
            EndMatchByMasterClient($"{winnerName} 님이 데이터 큐브 {targetWinScore}개를 먼저 반납했습니다!");
        }
    }

    /// <summary>
    /// [MasterClient 전용] 대시 강탈 성공 시 호출되어 해당 플레이어의 강탈 횟수(+1)를 기록합니다.
    /// </summary>
    public void AddStealCountByMasterClient(int actorNumber)
    {
        if (!PhotonNetwork.IsMasterClient || currentState != GameState.Playing)
            return;

        if (!stealsByActor.ContainsKey(actorNumber))
            stealsByActor[actorNumber] = 0;

        stealsByActor[actorNumber] += 1;
        BroadcastAllStatsFromMaster();
    }

    /// <summary>
    /// 큐브 획득/드롭/반납 시 동점자 1순위 판정 및 스코어보드 아이콘 표시를 위해 보유 상태를 갱신합니다.
    /// </summary>
    public void SetPlayerHoldingCube(int actorNumber, bool isHolding)
    {
        if (isHolding)
            cubeHolderActors.Add(actorNumber);
        else
            cubeHolderActors.Remove(actorNumber);

        OnScoresUpdated?.Invoke();
    }

    public int GetScore(int actorNumber) => scoreByActor.TryGetValue(actorNumber, out int val) ? val : 0;
    public int GetStealCount(int actorNumber) => stealsByActor.TryGetValue(actorNumber, out int val) ? val : 0;
    public bool IsPlayerHoldingCube(int actorNumber) => cubeHolderActors.Contains(actorNumber);

    /// <summary>
    /// 현재 접속 중인 참가자들의 정렬된 실시간 순위표를 생성해 반환합니다. (스코어보드·결과창 공용)
    /// </summary>
    public List<PlayerMatchResult> BuildSortedStandings()
    {
        List<PlayerMatchResult> standings = new List<PlayerMatchResult>();

        foreach (Player p in PhotonNetwork.PlayerList)
        {
            int actorNum = p.ActorNumber;
            int colorIdx = 0;
            if (p.CustomProperties.TryGetValue(PlayerCustomization.PROP_COLOR_INDEX, out object cObj))
            {
                colorIdx = (int)cObj;
            }

            standings.Add(new PlayerMatchResult
            {
                ActorNumber = actorNum,
                Nickname = string.IsNullOrEmpty(p.NickName) ? $"Player {actorNum}" : p.NickName,
                NeonColor = PlayerCustomization.GetColorByIndex(colorIdx),
                Score = GetScore(actorNum),
                Steals = GetStealCount(actorNum),
                IsHoldingCube = IsPlayerHoldingCube(actorNum),
                Rank = 1,
                IsWinner = false
            });
        }

        // 기획서 3.4 승패 및 동점자 처리(Tie-Breaker) 정렬 규칙:
        // 1순위: 반납 점수 높은 순 -> 2순위: 현재 큐브 보유자 -> 3순위: 대시 강탈 횟수 많은 순
        standings.Sort((a, b) =>
        {
            int scoreCmp = b.Score.CompareTo(a.Score);
            if (scoreCmp != 0) return scoreCmp;

            int cubeCmp = b.IsHoldingCube.CompareTo(a.IsHoldingCube);
            if (cubeCmp != 0) return cubeCmp;

            int stealCmp = b.Steals.CompareTo(a.Steals);
            if (stealCmp != 0) return stealCmp;

            return a.ActorNumber.CompareTo(b.ActorNumber);
        });

        // 공동 순위 및 공동 우승(Tie) 판정 부여
        for (int i = 0; i < standings.Count; i++)
        {
            if (i == 0)
            {
                standings[i].Rank = 1;
                standings[i].IsWinner = true;
            }
            else
            {
                PlayerMatchResult prev = standings[i - 1];
                bool isTiedWithPrev =
                    standings[i].Score == prev.Score &&
                    standings[i].IsHoldingCube == prev.IsHoldingCube &&
                    standings[i].Steals == prev.Steals;

                standings[i].Rank = isTiedWithPrev ? prev.Rank : (i + 1);
                standings[i].IsWinner = (standings[i].Rank == 1);
            }
        }

        return standings;
    }

    // =========================================================================
    // MasterClient 경기 종료 및 전체 RPC 브로드캐스트
    // =========================================================================

    /// <summary>
    /// [MasterClient 전용] 경기 종료 시 최종 점수를 직렬화해 모든 클라이언트에 결과 정산 RPC를 전송합니다.
    /// </summary>
    private void EndMatchByMasterClient(string endReason)
    {
        if (!PhotonNetwork.IsMasterClient || currentState != GameState.Playing)
            return;

        UpdateRoomStateProperties(GameState.Result, 0d);

        // 모든 참가자가 완전히 동일한 수치로 결과창을 그리도록 최종 배열을 함께 전송
        BuildSerializedStatArrays(out int[] actors, out int[] scores, out int[] steals, out bool[] holdings);
        photonView.RPC(nameof(RPC_EndMatch), RpcTarget.All, endReason, actors, scores, steals, holdings);
    }

    private void BroadcastAllStatsFromMaster()
    {
        if (!PhotonNetwork.IsMasterClient) return;

        BuildSerializedStatArrays(out int[] actors, out int[] scores, out int[] steals, out bool[] holdings);
        photonView.RPC(nameof(RPC_SyncAllStats), RpcTarget.All, actors, scores, steals, holdings);
    }

    private void BuildSerializedStatArrays(out int[] actors, out int[] scores, out int[] steals, out bool[] holdings)
    {
        Player[] players = PhotonNetwork.PlayerList;
        int count = players.Length;

        actors = new int[count];
        scores = new int[count];
        steals = new int[count];
        holdings = new bool[count];

        for (int i = 0; i < count; i++)
        {
            int actorNum = players[i].ActorNumber;
            actors[i] = actorNum;
            scores[i] = GetScore(actorNum);
            steals[i] = GetStealCount(actorNum);
            holdings[i] = IsPlayerHoldingCube(actorNum);
        }
    }

    // =========================================================================
    // Photon RPC 수신부 (모든 클라이언트에서 동일 실행)
    // =========================================================================

    [PunRPC]
    private void RPC_StartMatch(float duration, double endNetworkTime)
    {
        ResetAllPlayerStatsInternal();
        syncedRoundEndNetworkTime = endNetworkTime;
        timerSyncBroadcastAccum = 0f;

        // 로컬 아바타를 모서리 스폰 지점으로 재배치하고 큐브 상태 해제
        ResetLocalPlayerToSpawnPoint();

        ApplyLocalState(GameState.Playing, duration, true);

        if (chatManager != null)
        {
            chatManager.AddSystemMessage($"경기 시작! 어둠 속에서 데이터 큐브 {targetWinScore}개를 먼저 중앙 포털에 반납하세요!");
        }
    }

    [PunRPC]
    private void RPC_SyncTimer(float fallbackRemaining, double endNetworkTime)
    {
        syncedRoundEndNetworkTime = endNetworkTime;
        remainingTime = Mathf.Max(0f, fallbackRemaining);
        OnTimerUpdated?.Invoke(remainingTime);
    }

    [PunRPC]
    private void RPC_SyncAllStats(int[] actors, int[] scores, int[] steals, bool[] holdings)
    {
        ApplySerializedStats(actors, scores, steals, holdings);
        OnScoresUpdated?.Invoke();
    }

    [PunRPC]
    private void RPC_EndMatch(string endReason, int[] actors, int[] scores, int[] steals, bool[] holdings)
    {
        ApplySerializedStats(actors, scores, steals, holdings);
        syncedRoundEndNetworkTime = 0d;
        resultCountdownTimer = resultReturnCountdown;

        // 최종 순위표 산출
        lastMatchResults = BuildSortedStandings();

        // 결과창 표시 중 플레이어 이동 잠금
        SetLocalPlayerGameplayLock(true);

        ApplyLocalState(GameState.Result, remainingTime, true);

        if (chatManager != null)
        {
            chatManager.AddSystemMessage(endReason);
        }

        OnScoresUpdated?.Invoke();
        OnMatchEnded?.Invoke(lastMatchResults);
    }

    [PunRPC]
    private void RPC_ReturnToWaitingRoom()
    {
        ResetAllPlayerStatsInternal();
        syncedRoundEndNetworkTime = 0d;
        resultCountdownTimer = 0f;

        // 대기 광장 복귀 시 이동 잠금 해제 및 스폰 포인트 정돈
        SetLocalPlayerGameplayLock(false);
        ResetLocalPlayerToSpawnPoint();

        ApplyLocalState(GameState.WaitingRoom, roundDuration, true);

        if (chatManager != null)
        {
            chatManager.AddSystemMessage("3D 네온 대기 광장으로 복귀했습니다.");
        }
    }

    // =========================================================================
    // Photon 네트워크 입장/퇴장 콜백
    // =========================================================================

    public override void OnPlayerEnteredRoom(Player newPlayer)
    {
        EnsureAllCurrentPlayersRegistered();
        OnScoresUpdated?.Invoke();

        // 방장이 새 참가자에게 현재 점수판 정보를 즉시 동기화
        if (PhotonNetwork.IsMasterClient)
        {
            BroadcastAllStatsFromMaster();
        }
    }

    public override void OnPlayerLeftRoom(Player otherPlayer)
    {
        if (otherPlayer != null)
        {
            cubeHolderActors.Remove(otherPlayer.ActorNumber);
        }
        OnScoresUpdated?.Invoke();
    }

    // =========================================================================
    // 내부 유틸리티 (조명 전환, 스폰 초기화, 프로퍼티 갱신)
    // =========================================================================

    /// <summary>
    /// 상태 변경 시 Directional Light 밝기를 즉시 전환하고 구독 중인 모든 매니저에 알림을 보냅니다.
    /// </summary>
    private void ApplyLocalState(GameState newState, float newRemainingTime, bool notifyEvents)
    {
        currentState = newState;
        remainingTime = Mathf.Max(0f, newRemainingTime);

        // 기획서 5.1: WaitingRoom(밝음 1.0) <-> Playing(암전 0.05) <-> Result(0.55)
        if (mainDirectionalLight != null)
        {
            switch (currentState)
            {
                case GameState.WaitingRoom:
                    mainDirectionalLight.intensity = waitingLightIntensity;
                    break;
                case GameState.Playing:
                    mainDirectionalLight.intensity = playingLightIntensity;
                    break;
                case GameState.Result:
                    mainDirectionalLight.intensity = resultLightIntensity;
                    break;
            }
        }

        Debug.Log($"[GameManager] 상태 전환 -> {currentState} (남은 시간: {remainingTime:F1}초)");

        OnTimerUpdated?.Invoke(remainingTime);
        OnScoresUpdated?.Invoke();

        if (notifyEvents)
        {
            OnGameStateChanged?.Invoke(currentState);
        }
    }

    private void UpdateRoomStateProperties(GameState state, double endNetworkTime)
    {
        if (!PhotonNetwork.InRoom || !PhotonNetwork.IsMasterClient) return;

        Hashtable props = new Hashtable
        {
            { ROOM_PROP_STATE, (int)state },
            { ROOM_PROP_END_TIME, endNetworkTime }
        };
        PhotonNetwork.CurrentRoom.SetCustomProperties(props);
    }

    private void ResetAllPlayerStatsInternal()
    {
        scoreByActor.Clear();
        stealsByActor.Clear();
        cubeHolderActors.Clear();
        EnsureAllCurrentPlayersRegistered();
    }

    private void EnsureAllCurrentPlayersRegistered()
    {
        if (!PhotonNetwork.InRoom) return;

        foreach (Player p in PhotonNetwork.PlayerList)
        {
            if (!scoreByActor.ContainsKey(p.ActorNumber)) scoreByActor[p.ActorNumber] = 0;
            if (!stealsByActor.ContainsKey(p.ActorNumber)) stealsByActor[p.ActorNumber] = 0;
        }
    }

    private void ApplySerializedStats(int[] actors, int[] scores, int[] steals, bool[] holdings)
    {
        scoreByActor.Clear();
        stealsByActor.Clear();
        cubeHolderActors.Clear();

        if (actors == null) return;

        for (int i = 0; i < actors.Length; i++)
        {
            int actorNum = actors[i];
            scoreByActor[actorNum] = (scores != null && i < scores.Length) ? scores[i] : 0;
            stealsByActor[actorNum] = (steals != null && i < steals.Length) ? steals[i] : 0;

            if (holdings != null && i < holdings.Length && holdings[i])
            {
                cubeHolderActors.Add(actorNum);
            }
        }
    }

    /// <summary>
    /// 로컬 플레이어 아바타를 지정 모서리 스폰 지점으로 되돌리고 큐브 보유 상태를 초기화합니다.
    /// </summary>
    private void ResetLocalPlayerToSpawnPoint()
    {
        GameObject localObj = RoomPlayerSpawner.LocalPlayerObject;
        if (localObj == null || playerSpawner == null) return;

        int slotIdx = playerSpawner.GetLocalPlayerSlotIndex();
        Vector3 spawnPos = playerSpawner.GetSpawnPositionByIndex(slotIdx);

        Vector3 lookDir = Vector3.zero - spawnPos;
        lookDir.y = 0f;
        Quaternion spawnRot = (lookDir.sqrMagnitude > 0.001f)
            ? Quaternion.LookRotation(lookDir.normalized)
            : Quaternion.identity;

        PlayerController pc = localObj.GetComponent<PlayerController>();
        if (pc != null)
        {
            pc.SetHoldingCube(false);
            pc.SetInputLocked(false);
            pc.TeleportTo(spawnPos, spawnRot);
        }

        EchoEmitter emitter = localObj.GetComponent<EchoEmitter>();
        if (emitter != null)
        {
            emitter.SetInputLocked(false);
        }
    }

    private void SetLocalPlayerGameplayLock(bool locked)
    {
        GameObject localObj = RoomPlayerSpawner.LocalPlayerObject;
        if (localObj == null) return;

        PlayerController pc = localObj.GetComponent<PlayerController>();
        if (pc != null) pc.SetInputLocked(locked);

        EchoEmitter emitter = localObj.GetComponent<EchoEmitter>();
        if (emitter != null) emitter.SetInputLocked(locked);
    }

    private string GetPlayerNickname(int actorNumber)
    {
        if (PhotonNetwork.InRoom && PhotonNetwork.CurrentRoom != null)
        {
            Player p = PhotonNetwork.CurrentRoom.GetPlayer(actorNumber);
            if (p != null && !string.IsNullOrEmpty(p.NickName))
            {
                return p.NickName;
            }
        }
        return $"Player {actorNumber}";
    }

    private void OnDestroy()
    {
        if (Instance == this)
        {
            Instance = null;
        }
    }
}