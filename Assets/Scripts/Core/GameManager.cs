using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Photon.Pun;
using Photon.Realtime;
using Hashtable = ExitGames.Client.Photon.Hashtable; // System.Collections.Hashtable 충돌 방지

/// <summary>
/// 에코 시티의 전체 경기 흐름을 정의하는 3단계 상태 머신입니다. (기획서 3.1 기준)
/// </summary>
public enum GameState
{
    WaitingRoom = 0, // 3D 네온 대기 광장 (밝은 조명, 자유 이동·채팅·음파 테스트)
    Playing = 1,     // 본 경기 진행 중 (완전 암전 조명, 180초 제한, 큐브 쟁탈 및 AI 드론 활성)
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
/// 또한 상태별 완전 암전 조명(Directional + Ambient + Reflection + Camera 배경) 전환,
/// 상태별 BGM 크로스페이드(대기 광장 / 본 경기 암전 / 결과 정산), 경기 이벤트 효과음을 함께 제어합니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
public class GameManager : MonoBehaviourPunCallbacks
{
    // === Room.CustomProperties 동기화용 키 상수 ===
    private const string ROOM_PROP_STATE = "EchoGameState";
    private const string ROOM_PROP_END_TIME = "EchoRoundEndTime";

    // === 절차적 BGM / 이벤트 효과음 캐시 (최초 1회만 생성) ===
    private const int AUDIO_SAMPLE_RATE = 44100;
    private static AudioClip synthWaitingBgm;
    private static AudioClip synthPlayingBgm;
    private static AudioClip synthResultBgm;
    private static AudioClip synthMatchStartSfx;
    private static AudioClip synthScoreDeliverSfx;
    private static AudioClip synthMatchEndSfx;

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
    [SerializeField] private bool allowSoloDebugStart = false;

    [Tooltip("결과창에서 자동으로 대기 광장으로 복귀할지 여부 및 카운트다운 시간(초)")]
    [SerializeField] private bool autoReturnToWaitingRoom = true;
    [SerializeField] private float resultReturnCountdown = 5.0f;

    [Header("조명 및 완전 암전 전환 연출 (기획서 3.2 · 5.1 · 8.1 기준)")]
    [Tooltip("씬의 Directional Light를 드래그 연결 (비우면 자동 탐색)")]
    [SerializeField] private Light mainDirectionalLight;

    [Tooltip("대기 광장 조명 밝기")]
    [SerializeField] private float waitingLightIntensity = 1.0f;

    [Tooltip("본 경기 완전 암전 조명 밝기 (0 = 완전 소등, 음파 빛만 지형 노출)")]
    [SerializeField] private float playingLightIntensity = 0.0f;

    [Tooltip("결과 정산 화면 조명 밝기")]
    [SerializeField] private float resultLightIntensity = 0.55f;

    [Tooltip("대기 광장 환경광 색상 (밝은 네온 도시 톤)")]
    [SerializeField] private Color waitingAmbientColor = new Color(0.28f, 0.33f, 0.45f);

    [Tooltip("본 경기 환경광 색상 (기획서 3.2: Ambient Light = Black)")]
    [SerializeField] private Color playingAmbientColor = Color.black;

    [Tooltip("결과 정산 환경광 색상")]
    [SerializeField] private Color resultAmbientColor = new Color(0.16f, 0.20f, 0.28f);

    [Tooltip("대기 광장 및 결과창 카메라 배경색")]
    [SerializeField] private Color waitingCameraBackground = new Color(0.05f, 0.07f, 0.13f);

    [Header("개발 단계 테스트 단축키 (방장 전용)")]
    [Tooltip("체크 시 방장이 F9(경기 시작), F10(대기 광장 복귀) 키로 상태 전환 테스트 가능")]
    [SerializeField] private bool enableDebugHotkeys = false;

    [Header("배경음(BGM) 설정 (커스텀 mp3/wav 연결 시 우선 재생, 비우면 내장 신스 재생)")]
    [Tooltip("대기 광장·본 경기·결과창 배경음 재생 여부")]
    [SerializeField] private bool enableGameBgm = true;

    [Tooltip("대기 광장(WaitingRoom) 배경음")]
    [SerializeField] private AudioClip waitingRoomBgmClip;

    [Tooltip("본 경기 암전(Playing) 배경음 — 음파 소리를 가리지 않도록 잔잔한 긴장감 곡 권장")]
    [SerializeField] private AudioClip playingBgmClip;

    [Tooltip("결과 정산(Result) 배경음")]
    [SerializeField] private AudioClip resultBgmClip;

    [Tooltip("인게임 배경음 목표 볼륨 (음파 효과음이 잘 들리도록 0.25 ~ 0.40 권장)")]
    [Range(0f, 1f)]
    [SerializeField] private float bgmVolume = 0.34f;

    [Tooltip("상태 전환 시 이전 BGM과 새 BGM이 자연스럽게 겹쳐 바뀌는 크로스페이드 시간 (초)")]
    [SerializeField] private float bgmCrossfadeDuration = 1.4f;

    [Header("경기 이벤트 효과음 설정 (선택: 비우면 내장 신스 재생)")]
    [SerializeField] private bool enableEventSfx = true;

    [Tooltip("경기 시작(암전 전환) 효과음")]
    [SerializeField] private AudioClip matchStartSfxClip;

    [Tooltip("중앙 포털 큐브 반납(+1점) 효과음")]
    [SerializeField] private AudioClip scoreDeliverSfxClip;

    [Tooltip("경기 종료·우승 정산 효과음")]
    [SerializeField] private AudioClip matchEndSfxClip;

    [Range(0f, 1f)]
    [SerializeField] private float eventSfxVolume = 0.68f;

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

    // === 내부 2채널 크로스페이드 BGM 및 이벤트 SFX 오디오 소스 ===
    private AudioSource bgmSourceA;
    private AudioSource bgmSourceB;
    private AudioSource activeBgmSource;
    private AudioSource fadingOutBgmSource;
    private AudioSource sfxAudioSource;
    private float crossfadeElapsed = 0f;
    private float fadeOutStartVolume = 0f;
    private bool isCrossfadingBgm = false;

    // === 공개 읽기 전용 프로퍼티 ===
    public GameState CurrentState => currentState;
    public float RemainingTime => Mathf.Max(0f, remainingTime);
    public float ResultCountdownRemaining => Mathf.Max(0f, resultCountdownTimer);
    public int TargetWinScore => targetWinScore;
    public int MinPlayersToStart => minPlayersToStart;
    public bool AllowSoloDebugStart => allowSoloDebugStart;
    public IReadOnlyList<PlayerMatchResult> LastMatchResults => lastMatchResults;

    /// <summary>
    /// 에디터 Play 재시작 시 이전 정적 참조와 합성 클립 캐시가 남지 않도록 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticState()
    {
        Instance = null;
        synthWaitingBgm = null;
        synthPlayingBgm = null;
        synthResultBgm = null;
        synthMatchStartSfx = null;
        synthScoreDeliverSfx = null;
        synthMatchEndSfx = null;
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

        // BGM 크로스페이드용 2채널 + 이벤트 효과음 1채널을 코드로 자동 생성 (에디터 수동 연결 불필요)
        InitializeRuntimeAudioSources();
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
        // 상태 전환 시 BGM 볼륨 크로스페이드는 씬 실행 중 항상 부드럽게 갱신
        UpdateBgmCrossfade();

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
    // 점수 · 강탈 횟수 · 큐브 보유 상태 갱신 (CubeManager / PortalZone 연동)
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
        PlayMatchEventSfx(matchStartSfxClip, GetOrCreateMatchStartSfx());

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
        int prevTotalScore = GetSumOfAllScores();
        ApplySerializedStats(actors, scores, steals, holdings);
        int newTotalScore = GetSumOfAllScores();

        // 경기 중 누군가 포털에 큐브를 반납해 총점이 올랐다면 모든 참가자에게 득점 효과음 재생
        if (currentState == GameState.Playing && newTotalScore > prevTotalScore)
        {
            PlayMatchEventSfx(scoreDeliverSfxClip, GetOrCreateScoreDeliverSfx());
        }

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
        PlayMatchEventSfx(matchEndSfxClip, GetOrCreateMatchEndSfx());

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
    // 완전 암전 조명 제어 (Directional + Ambient + Reflection + Camera 배경)
    // =========================================================================

    /// <summary>
    /// 기획서 3.2 핵심 연출 구현:
    /// Playing 상태 진입 시 직사광(Directional), 환경광(Ambient Light = Black),
    /// Skybox 반사광(Reflection = 0), 카메라 배경을 모두 차단하여
    /// 오직 음파(EchoWave)의 빛이 닿는 벽면과 바닥만 일시적으로 노출되도록 제어합니다.
    /// </summary>
    private void ApplyEnvironmentLighting(GameState state)
    {
        RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.fog = false;

        Camera mainCam = Camera.main;
        if (mainCam != null)
        {
            mainCam.clearFlags = CameraClearFlags.SolidColor;
        }

        switch (state)
        {
            case GameState.WaitingRoom:
                if (mainDirectionalLight != null)
                {
                    mainDirectionalLight.enabled = true;
                    mainDirectionalLight.intensity = waitingLightIntensity;
                }
                RenderSettings.ambientLight = waitingAmbientColor;
                RenderSettings.reflectionIntensity = 0.85f;
                if (mainCam != null) mainCam.backgroundColor = waitingCameraBackground;
                break;

            case GameState.Playing:
                // 본 경기 완전 암전: 직사광·환경광·반사광·배경을 모두 0(Black)으로 차단
                if (mainDirectionalLight != null)
                {
                    mainDirectionalLight.intensity = playingLightIntensity;
                    mainDirectionalLight.enabled = (playingLightIntensity > 0.001f);
                }
                RenderSettings.ambientLight = playingAmbientColor; // Color.black
                RenderSettings.reflectionIntensity = 0.0f;         // 바닥·벽면 하늘 반사 완전 차단
                if (mainCam != null) mainCam.backgroundColor = Color.black;
                break;

            case GameState.Result:
                if (mainDirectionalLight != null)
                {
                    mainDirectionalLight.enabled = true;
                    mainDirectionalLight.intensity = resultLightIntensity;
                }
                RenderSettings.ambientLight = resultAmbientColor;
                RenderSettings.reflectionIntensity = 0.45f;
                if (mainCam != null) mainCam.backgroundColor = waitingCameraBackground;
                break;
        }
    }

    // =========================================================================
    // 상태별 BGM 크로스페이드 및 경기 이벤트 효과음 시스템
    // =========================================================================

    /// <summary>
    /// 2채널 BGM 크로스페이드 소스와 1채널 이벤트 SFX 소스를 런타임에 자동 구성합니다.
    /// </summary>
    private void InitializeRuntimeAudioSources()
    {
        bgmSourceA = CreateConfigured2DAudioSource(true);
        bgmSourceB = CreateConfigured2DAudioSource(true);
        sfxAudioSource = CreateConfigured2DAudioSource(false);

        activeBgmSource = bgmSourceA;
        fadingOutBgmSource = bgmSourceB;
    }

    private AudioSource CreateConfigured2DAudioSource(bool loop)
    {
        AudioSource src = gameObject.AddComponent<AudioSource>();
        src.playOnAwake = false;
        src.loop = loop;
        src.spatialBlend = 0f; // 2D 스테레오 출력
        src.volume = 0f;
        return src;
    }

    /// <summary>
    /// 현재 경기 상태(WaitingRoom / Playing / Result)에 맞는 BGM으로 부드럽게 교차 전환(Crossfade)합니다.
    /// </summary>
    private void CrossfadeBgmForState(GameState state)
    {
        if (!enableGameBgm || activeBgmSource == null || fadingOutBgmSource == null)
            return;

        AudioClip targetClip = GetBgmClipForState(state);
        if (targetClip == null) return;

        // 이미 같은 트랙이 재생 중이라면 처음부터 다시 틀지 않고 그대로 유지
        if (activeBgmSource.isPlaying && activeBgmSource.clip == targetClip)
            return;

        // 기존 활성 채널을 페이드아웃 채널로 넘기고, 새 채널에서 다음 BGM 시작
        AudioSource prevActive = activeBgmSource;
        activeBgmSource = fadingOutBgmSource;
        fadingOutBgmSource = prevActive;

        fadeOutStartVolume = fadingOutBgmSource.isPlaying ? fadingOutBgmSource.volume : 0f;

        activeBgmSource.clip = targetClip;
        activeBgmSource.volume = 0f;
        activeBgmSource.loop = true;
        activeBgmSource.Play();

        crossfadeElapsed = 0f;
        isCrossfadingBgm = true;
    }

    /// <summary>
    /// 매 프레임 BGM 크로스페이드 볼륨 보간을 처리합니다.
    /// </summary>
    private void UpdateBgmCrossfade()
    {
        if (!isCrossfadingBgm) return;

        crossfadeElapsed += Time.unscaledDeltaTime;
        float t = (bgmCrossfadeDuration > 0.05f) ? Mathf.Clamp01(crossfadeElapsed / bgmCrossfadeDuration) : 1f;

        if (activeBgmSource != null)
        {
            activeBgmSource.volume = Mathf.Lerp(0f, bgmVolume, t);
        }

        if (fadingOutBgmSource != null && fadingOutBgmSource.isPlaying)
        {
            fadingOutBgmSource.volume = Mathf.Lerp(fadeOutStartVolume, 0f, t);
            if (t >= 1f)
            {
                fadingOutBgmSource.Stop();
            }
        }

        if (t >= 1f)
        {
            isCrossfadingBgm = false;
        }
    }

    private AudioClip GetBgmClipForState(GameState state)
    {
        switch (state)
        {
            case GameState.WaitingRoom:
                if (waitingRoomBgmClip != null) return waitingRoomBgmClip;
                if (synthWaitingBgm == null) synthWaitingBgm = CreateSeamlessWaitingBgm();
                return synthWaitingBgm;

            case GameState.Playing:
                if (playingBgmClip != null) return playingBgmClip;
                if (synthPlayingBgm == null) synthPlayingBgm = CreateSeamlessPlayingBgm();
                return synthPlayingBgm;

            case GameState.Result:
                if (resultBgmClip != null) return resultBgmClip;
                if (synthResultBgm == null) synthResultBgm = CreateSeamlessResultBgm();
                return synthResultBgm;

            default:
                return null;
        }
    }

    private void PlayMatchEventSfx(AudioClip customClip, AudioClip fallbackClip)
    {
        if (!enableEventSfx || sfxAudioSource == null || eventSfxVolume <= 0.001f)
            return;

        AudioClip clip = (customClip != null) ? customClip : fallbackClip;
        if (clip != null)
        {
            sfxAudioSource.PlayOneShot(clip, eventSfxVolume);
        }
    }

    // =========================================================================
    // 내장 절차적 BGM(무이음매 8초 루프) 및 이벤트 효과음 합성기
    // =========================================================================

    /// <summary>
    /// [대기 광장 기본 BGM] 밝은 3D 네온 광장 분위기의 안정적인 Dm9 앰비언트 패드 (8초 무이음매 루프)
    /// </summary>
    private static AudioClip CreateSeamlessWaitingBgm()
    {
        const float loopLen = 8.0f;
        int samples = Mathf.RoundToInt(AUDIO_SAMPLE_RATE * loopLen);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)AUDIO_SAMPLE_RATE;
            float lfo1 = 0.55f + 0.45f * Mathf.Sin(2f * Mathf.PI * 0.125f * t - Mathf.PI * 0.5f);
            float lfo2 = 0.60f + 0.40f * Mathf.Sin(2f * Mathf.PI * 0.25f * t);

            // Dm9 기반 (D2 73.5Hz, A2 110Hz, F3 174.625Hz, C4 261.625Hz, E4 329.625Hz)
            float bass = Mathf.Sin(2f * Mathf.PI * 73.5f * t) * 0.30f + Mathf.Sin(2f * Mathf.PI * 110.0f * t) * 0.15f;
            float pad =
                Mathf.Sin(2f * Mathf.PI * 174.625f * t) * 0.14f * lfo1 +
                Mathf.Sin(2f * Mathf.PI * 261.625f * t) * 0.10f * lfo2 +
                Mathf.Sin(2f * Mathf.PI * 329.625f * t) * 0.06f * (1f - lfo1 * 0.4f);

            // 2초마다 부드럽게 반짝이는 네온 신스 플럭
            float beatT = t % 2.0f;
            float arpFreq = ((int)(t / 2.0f) % 2 == 0) ? 293.625f : 329.625f;
            float pluckEnv = Mathf.Clamp01(beatT / 0.03f) * Mathf.Exp(-beatT * 3.8f);
            float pluck = Mathf.Sin(2f * Mathf.PI * arpFreq * t) * pluckEnv * 0.10f;

            data[i] = (float)Math.Tanh((bass + pad + pluck) * 0.72f);
        }

        return BuildAudioClip("Synth_WaitingRoomBGM", data);
    }

    /// <summary>
    /// [본 경기 암전 기본 BGM] 음파 소리를 방해하지 않으면서 어둠 속 긴장감을 주는 저음 심박 드론 (8초 무이음매 루프)
    /// </summary>
    private static AudioClip CreateSeamlessPlayingBgm()
    {
        const float loopLen = 8.0f;
        int samples = Mathf.RoundToInt(AUDIO_SAMPLE_RATE * loopLen);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)AUDIO_SAMPLE_RATE;
            float tensionLfo = 0.50f + 0.50f * Mathf.Sin(2f * Mathf.PI * 0.25f * t);

            // 1. 어두운 도시 정전 저음 드론 (D1 36.75Hz + D2 73.5Hz + A2 110Hz)
            float subDrone =
                Mathf.Sin(2f * Mathf.PI * 36.75f * t) * 0.28f +
                Mathf.Sin(2f * Mathf.PI * 73.5f * t) * 0.22f +
                Mathf.Sin(2f * Mathf.PI * 110.0f * t) * 0.08f * tensionLfo;

            // 2. 1초 간격의 은밀한 심박 펄스 (60 BPM 더블 비트 느낌)
            float secT = t % 1.0f;
            float beat1 = Mathf.Clamp01(secT / 0.015f) * Mathf.Exp(-secT * 10.5f);
            float secT2 = Mathf.Max(0f, secT - 0.25f);
            float beat2 = (secT >= 0.25f) ? Mathf.Clamp01(secT2 / 0.015f) * Mathf.Exp(-secT2 * 14f) * 0.55f : 0f;
            float heartbeat = Mathf.Sin(2f * Mathf.PI * 55.0f * t) * (beat1 + beat2) * 0.28f;

            // 3. 단2도/완전5도 긴장감 텍스처 (Eb3 155.5Hz 극저음량)
            float eerie = Mathf.Sin(2f * Mathf.PI * 155.5f * t) * 0.035f * (1f - tensionLfo);

            data[i] = (float)Math.Tanh((subDrone + heartbeat + eerie) * 0.78f);
        }

        return BuildAudioClip("Synth_PlayingTensionBGM", data);
    }

    /// <summary>
    /// [결과 정산 기본 BGM] 경기 종료 후 긴장이 풀리는 웅장한 Dmaj9 패드 (8초 무이음매 루프)
    /// </summary>
    private static AudioClip CreateSeamlessResultBgm()
    {
        const float loopLen = 8.0f;
        int samples = Mathf.RoundToInt(AUDIO_SAMPLE_RATE * loopLen);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)AUDIO_SAMPLE_RATE;
            float swell = 0.65f + 0.35f * Mathf.Sin(2f * Mathf.PI * 0.125f * t);

            // D2(73.5), A2(110), F#3(185), A3(220), C#4(277.25) 밝고 차분한 해결 화음
            float chord =
                Mathf.Sin(2f * Mathf.PI * 73.5f * t) * 0.26f +
                Mathf.Sin(2f * Mathf.PI * 110.0f * t) * 0.16f +
                Mathf.Sin(2f * Mathf.PI * 185.0f * t) * 0.14f * swell +
                Mathf.Sin(2f * Mathf.PI * 220.0f * t) * 0.12f * swell +
                Mathf.Sin(2f * Mathf.PI * 277.25f * t) * 0.07f;

            data[i] = (float)Math.Tanh(chord * 0.72f);
        }

        return BuildAudioClip("Synth_ResultBGM", data);
    }

    /// <summary>
    /// [경기 시작 암전 효과음] 도시 전력이 꺼지며 아레나가 암전되는 저음 파워다운 드롭
    /// </summary>
    private static AudioClip GetOrCreateMatchStartSfx()
    {
        if (synthMatchStartSfx != null) return synthMatchStartSfx;

        float length = 0.85f;
        int samples = Mathf.RoundToInt(AUDIO_SAMPLE_RATE * length);
        float[] data = new float[samples];
        double phase = 0.0;

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)AUDIO_SAMPLE_RATE;
            float p = t / length;
            float freq = Mathf.Lerp(175f, 34f, Mathf.Pow(p, 0.55f));
            phase += (2.0 * Math.PI * freq) / AUDIO_SAMPLE_RATE;

            float env = Mathf.Clamp01(t / 0.015f) * Mathf.Exp(-t * 3.1f);
            float tone = (float)Math.Tanh(Math.Sin(phase) * 1.4);
            data[i] = tone * env * 0.78f;
        }

        synthMatchStartSfx = BuildAudioClip("Synth_MatchStartBlackout", data);
        return synthMatchStartSfx;
    }

    /// <summary>
    /// [큐브 반납 득점 효과음] 중앙 포털 전송 성공을 알리는 깔끔한 3음 상승 신스
    /// </summary>
    private static AudioClip GetOrCreateScoreDeliverSfx()
    {
        if (synthScoreDeliverSfx != null) return synthScoreDeliverSfx;

        float length = 0.65f;
        int samples = Mathf.RoundToInt(AUDIO_SAMPLE_RATE * length);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)AUDIO_SAMPLE_RATE;

            float n1 = Mathf.Sin(2f * Mathf.PI * 293.66f * t) * Mathf.Clamp01(t / 0.01f) * Mathf.Exp(-t * 7.0f);
            float t2 = Mathf.Max(0f, t - 0.08f);
            float n2 = (t >= 0.08f) ? Mathf.Sin(2f * Mathf.PI * 440.00f * t2) * Mathf.Clamp01(t2 / 0.01f) * Mathf.Exp(-t2 * 7.0f) : 0f;
            float t3 = Mathf.Max(0f, t - 0.16f);
            float n3 = (t >= 0.16f) ? Mathf.Sin(2f * Mathf.PI * 587.33f * t3) * Mathf.Clamp01(t3 / 0.01f) * Mathf.Exp(-t3 * 5.2f) : 0f;

            data[i] = (n1 * 0.35f + n2 * 0.35f + n3 * 0.42f) * 0.78f;
        }

        synthScoreDeliverSfx = BuildAudioClip("Synth_ScoreDeliver", data);
        return synthScoreDeliverSfx;
    }

    /// <summary>
    /// [경기 종료 효과음] 승패가 확정되었음을 알리는 묵직한 신스 마무리 화음
    /// </summary>
    private static AudioClip GetOrCreateMatchEndSfx()
    {
        if (synthMatchEndSfx != null) return synthMatchEndSfx;

        float length = 1.25f;
        int samples = Mathf.RoundToInt(AUDIO_SAMPLE_RATE * length);
        float[] data = new float[samples];

        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)AUDIO_SAMPLE_RATE;
            float env = Mathf.Clamp01(t / 0.025f) * Mathf.Exp(-t * 2.4f);

            float bass = Mathf.Sin(2f * Mathf.PI * 146.83f * t) * 0.36f;
            float mid = Mathf.Sin(2f * Mathf.PI * 220.00f * t) * 0.26f;
            float third = Mathf.Sin(2f * Mathf.PI * 369.99f * t) * 0.22f;
            float top = Mathf.Sin(2f * Mathf.PI * 587.33f * t) * 0.18f;

            data[i] = (float)Math.Tanh((bass + mid + third + top) * env * 1.15f) * 0.78f;
        }

        synthMatchEndSfx = BuildAudioClip("Synth_MatchEnd", data);
        return synthMatchEndSfx;
    }

    private static AudioClip BuildAudioClip(string clipName, float[] samples)
    {
        AudioClip clip = AudioClip.Create(clipName, samples.Length, 1, AUDIO_SAMPLE_RATE, false);
        clip.SetData(samples, 0);
        return clip;
    }

    // =========================================================================
    // 내부 유틸리티 (조명 전환, 스폰 초기화, 프로퍼티 갱신)
    // =========================================================================

    /// <summary>
    /// 상태 변경 시 완전 암전 조명(Directional + Ambient + Reflection)과 상태별 BGM을 즉시 전환하고
    /// 구독 중인 모든 매니저에 알림을 보냅니다.
    /// </summary>
    private void ApplyLocalState(GameState newState, float newRemainingTime, bool notifyEvents)
    {
        currentState = newState;
        remainingTime = Mathf.Max(0f, newRemainingTime);

        // 직사광·환경광(Ambient)·반사광(Reflection)·카메라 배경 일괄 전환
        ApplyEnvironmentLighting(currentState);

        // 상태에 맞춰 대기 광장 / 본 경기 암전 / 결과 정산 BGM 자동 크로스페이드
        CrossfadeBgmForState(currentState);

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

    private int GetSumOfAllScores()
    {
        int sum = 0;
        foreach (var pair in scoreByActor)
        {
            sum += pair.Value;
        }
        return sum;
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