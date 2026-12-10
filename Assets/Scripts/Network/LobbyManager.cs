using System;
using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Photon.Pun;
using Photon.Realtime;
using Hashtable = ExitGames.Client.Photon.Hashtable; // System.Collections.Hashtable 충돌 방지

/// <summary>
/// [역할] 로비 씬(01_LobbyScene)에서 Photon 마스터 서버 접속,
/// 플레이어 닉네임 및 아바타 커스터마이징(컬러 6종·장식 3종) 저장과 CustomProperties 동기화,
/// 방 생성/입장/빠른 참가 처리, 그리고 로비 전용 배경음(BGM) 재생을 총괄하는 네트워크 매니저입니다.
/// </summary>
[RequireComponent(typeof(AudioSource))]
public class LobbyManager : MonoBehaviourPunCallbacks
{
    // === 게임 버전 및 방 규칙 상수 ===
    private const string GAME_VERSION = "1.0";
    private const byte MAX_PLAYERS = 4;                  // 기획서 기준 최대 4인
    private const string GAME_SCENE_NAME = "02_GameScene";

    // === 로컬 저장(PlayerPrefs) 키 ===
    private const string PREF_NICKNAME_KEY = "EchoCity_Nickname";
    private const string PREF_TOTAL_WINS_KEY = "EchoCity_TotalWins";
    private const string PREF_TOTAL_CUBES_KEY = "EchoCity_TotalCubes";

    // === 절차적 로비 앰비언트 BGM 캐시 (씬 재방문 시 재합성 끊김 방지) ===
    private const int BGM_SAMPLE_RATE = 44100;
    private static AudioClip synthLobbyBgmClip;

    [Header("좌측 패널 UI (닉네임 · 커스터마이징 · 전적)")]
    [Tooltip("플레이어 닉네임 입력창")]
    [SerializeField] private TMP_InputField nicknameInput;

    [Tooltip("네온 컬러 선택 버튼 6개 (순서: 시안, 마젠타, 라임, 오렌지, 퍼플, 화이트)")]
    [SerializeField] private Button[] colorButtons;

    [Tooltip("아바타 머리 장식 선택 버튼 3개 (순서: 헤일로, 안테나, 뿔)")]
    [SerializeField] private Button[] accessoryButtons;

    [Tooltip("내 누적 전적 표시 텍스트 (RankStorage와 동일 키 연동)")]
    [SerializeField] private TMP_Text statsText;

    [Header("중앙 3D 회전 미리보기")]
    [Tooltip("로비 중앙에 배치된 3D 아바타 프리뷰의 PlayerCustomization 컴포넌트")]
    [SerializeField] private PlayerCustomization avatarPreview;

    [Header("우측 패널 UI (방 접속 · 상태 표시)")]
    [Tooltip("방 이름(코드) 입력창")]
    [SerializeField] private TMP_InputField roomNameInput;

    [Tooltip("방 만들기 버튼")]
    [SerializeField] private Button createRoomButton;

    [Tooltip("입력한 방 이름으로 입장 버튼")]
    [SerializeField] private Button joinRoomButton;

    [Tooltip("빈 방 자동 입장(없으면 자동 생성) 버튼")]
    [SerializeField] private Button quickJoinButton;

    [Tooltip("Photon 서버 연결 및 오류 상태 안내 텍스트")]
    [SerializeField] private TMP_Text statusText;

    [Header("로비 배경음(BGM) 설정")]
    [Tooltip("로비 배경음을 재생할지 여부")]
    [SerializeField] private bool enableLobbyBgm = true;

    [Tooltip("커스텀 로비 BGM 음원 (mp3/wav 드래그 연결 시 우선 재생, 비우면 내장 다크 네온 앰비언트 재생)")]
    [SerializeField] private AudioClip lobbyBgmClip;

    [Tooltip("로비 BGM 목표 볼륨 (0.0 ~ 1.0)")]
    [Range(0f, 1f)]
    [SerializeField] private float lobbyBgmVolume = 0.42f;

    [Tooltip("로비 진입 시 BGM이 부드럽게 커지는 페이드인 시간 (초)")]
    [SerializeField] private float bgmFadeInDuration = 1.6f;

    // === 내부 실행 상태 ===
    private int selectedColorIdx = 0;
    private int selectedAccIdx = 0;

    private AudioSource bgmAudioSource;
    private float bgmFadeElapsed = 0f;
    private bool isBgmFadingIn = false;

    /// <summary>
    /// 에디터 Play 재시작 시 정적 합성 클립 캐시를 안전하게 초기화합니다.
    /// </summary>
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
    private static void ResetStaticBgmCache()
    {
        synthLobbyBgmClip = null;
    }

    private void Awake()
    {
        // 방장(MasterClient)이 씬을 이동할 때 같은 방의 다른 참가자도 자동으로 같은 씬을 로드하도록 설정
        PhotonNetwork.AutomaticallySyncScene = true;

        // 로비 배경음 전용 2D AudioSource 확보 및 초기 설정
        bgmAudioSource = GetComponent<AudioSource>();
        if (bgmAudioSource == null)
        {
            bgmAudioSource = gameObject.AddComponent<AudioSource>();
        }
        bgmAudioSource.playOnAwake = false;
        bgmAudioSource.loop = true;
        bgmAudioSource.spatialBlend = 0f; // 배경음이므로 거리 감쇠 없는 2D 스테레오 출력
    }

    private void Start()
    {
        // 1. 버튼 클릭 이벤트를 코드에서 자동 연결 (에디터 수동 연결 실수 방지)
        BindUIEvents();

        // 2. 저장된 닉네임, 커스터마이징, 전적 불러오기 및 UI 반영
        LoadSavedPlayerData();

        // 3. 로비 배경음 페이드인 재생 시작
        StartLobbyBgm();

        // 4. 서버 연결 상태 확인 후 접속 시작
        SetRoomButtonsInteractable(false);

        if (PhotonNetwork.IsConnectedAndReady)
        {
            // 게임 씬에서 로비로 돌아온 경우 이미 마스터 서버에 연결되어 있으므로 즉시 준비 상태로 전환
            UpdateStatus("서버 준비 완료 (Ready)", Color.green);
            SetRoomButtonsInteractable(true);
        }
        else
        {
            UpdateStatus("Photon 서버에 연결 중... (Connecting...)", Color.yellow);
            PhotonNetwork.GameVersion = GAME_VERSION;
            PhotonNetwork.ConnectUsingSettings();
        }
    }

    private void Update()
    {
        // 로비 진입 시 BGM 볼륨을 0에서 목표 볼륨까지 부드럽게 페이드인
        if (isBgmFadingIn && bgmAudioSource != null)
        {
            bgmFadeElapsed += Time.unscaledDeltaTime;
            float t = (bgmFadeInDuration > 0.01f) ? Mathf.Clamp01(bgmFadeElapsed / bgmFadeInDuration) : 1f;
            bgmAudioSource.volume = Mathf.Lerp(0f, lobbyBgmVolume, t);

            if (t >= 1f)
            {
                isBgmFadingIn = false;
            }
        }
    }

    // =========================================================================
    // 로비 배경음(BGM) 재생 및 다크 네온 앰비언트 합성기
    // =========================================================================

    /// <summary>
    /// 커스텀 BGM 음원(우선) 또는 무이음매(Seamless) 다크 네온 앰비언트 패드를 루프 재생합니다.
    /// </summary>
    private void StartLobbyBgm()
    {
        if (!enableLobbyBgm || bgmAudioSource == null) return;

        AudioClip clipToPlay = lobbyBgmClip;
        if (clipToPlay == null)
        {
            if (synthLobbyBgmClip == null)
            {
                synthLobbyBgmClip = CreateSeamlessLobbyAmbientClip();
            }
            clipToPlay = synthLobbyBgmClip;
        }

        if (clipToPlay == null) return;

        bgmAudioSource.clip = clipToPlay;
        bgmAudioSource.volume = 0f;
        bgmAudioSource.loop = true;
        bgmAudioSource.Play();

        bgmFadeElapsed = 0f;
        isBgmFadingIn = true;
    }

    /// <summary>
    /// [절차적 BGM] 모든 주파수를 8.0초 루프 주기의 정수 배수로 설계하여
    /// 끝부분 틱 잡음 없이 무한 반복되는 몽환적 사이버펑크 로비 앰비언트(Am9)를 합성합니다.
    /// </summary>
    private static AudioClip CreateSeamlessLobbyAmbientClip()
    {
        const float loopDuration = 8.0f; // 기본 주파수 단위: 1 / 8.0 = 0.125 Hz
        int totalSamples = Mathf.RoundToInt(BGM_SAMPLE_RATE * loopDuration);
        float[] data = new float[totalSamples];

        for (int i = 0; i < totalSamples; i++)
        {
            float t = i / (float)BGM_SAMPLE_RATE;

            // 느리게 숨 쉬듯 변하는 패드 호흡 LFO (8초 동안 정확히 1회·2회 순환)
            float slowBreath = 0.55f + 0.45f * Mathf.Sin(2f * Mathf.PI * 0.125f * t - Mathf.PI * 0.5f);
            float shimmerLfo = 0.60f + 0.40f * Mathf.Sin(2f * Mathf.PI * 0.25f * t);

            // 1. 깊은 네온 도시 베이스 드론 (A1 55Hz + A2 110Hz)
            float subDrone =
                Mathf.Sin(2f * Mathf.PI * 55.0f * t) * 0.34f +
                Mathf.Sin(2f * Mathf.PI * 110.0f * t) * 0.18f;

            // 2. 차분한 사이버펑크 단조 패드 (E3 165Hz, B3 247Hz, C4 261.625Hz, E4 329.625Hz)
            float pad =
                Mathf.Sin(2f * Mathf.PI * 165.0f * t) * 0.16f * slowBreath +
                Mathf.Sin(2f * Mathf.PI * 247.0f * t) * 0.09f * shimmerLfo +
                Mathf.Sin(2f * Mathf.PI * 261.625f * t) * 0.11f * slowBreath +
                Mathf.Sin(2f * Mathf.PI * 329.625f * t) * 0.06f * (1f - slowBreath * 0.5f);

            // 3. 2초 간격으로 은은하게 울리는 저음 맥박 펄스 (8초 동안 정확히 4박자)
            float beatLocal = t % 2.0f;
            float pulseEnv = Mathf.Clamp01(beatLocal / 0.08f) * Mathf.Exp(-beatLocal * 2.8f);
            float pulseTone = Mathf.Sin(2f * Mathf.PI * 110.0f * t) * pulseEnv * 0.14f;

            float mixed = (subDrone + pad + pulseTone) * 0.72f;
            data[i] = (float)Math.Tanh(mixed); // 부드러운 아날로그 새추레이션으로 클리핑 방지
        }

        AudioClip clip = AudioClip.Create("DarkSynth_LobbyAmbient", totalSamples, 1, BGM_SAMPLE_RATE, false);
        clip.SetData(data, 0);
        return clip;
    }

    // =========================================================================
    // UI 바인딩 · 프로필 로드 · 커스터마이징
    // =========================================================================

    /// <summary>
    /// Inspector에 연결된 모든 UI 버튼에 클릭 리스너를 등록합니다.
    /// </summary>
    private void BindUIEvents()
    {
        // 네온 컬러 버튼 6개에 색상 자동 채색 및 클릭 이벤트 연결
        if (colorButtons != null)
        {
            for (int i = 0; i < colorButtons.Length; i++)
            {
                if (colorButtons[i] == null) continue;

                int index = i; // 클로저 변수 캡처 방지용 지역 복사본
                Image btnImage = colorButtons[i].GetComponent<Image>();
                if (btnImage != null)
                {
                    btnImage.color = PlayerCustomization.GetColorByIndex(index);
                }

                colorButtons[i].onClick.AddListener(() => SelectColor(index));
            }
        }

        // 장식 선택 버튼 3개 클릭 이벤트 연결
        if (accessoryButtons != null)
        {
            for (int i = 0; i < accessoryButtons.Length; i++)
            {
                if (accessoryButtons[i] == null) continue;

                int index = i;
                accessoryButtons[i].onClick.AddListener(() => SelectAccessory(index));
            }
        }

        // 방 생성 / 입장 / 빠른 참가 버튼 연결
        if (createRoomButton != null)
            createRoomButton.onClick.AddListener(OnClickCreateRoom);

        if (joinRoomButton != null)
            joinRoomButton.onClick.AddListener(OnClickJoinRoom);

        if (quickJoinButton != null)
            quickJoinButton.onClick.AddListener(OnClickQuickJoin);
    }

    /// <summary>
    /// 이전 실행에서 저장해 둔 닉네임, 커스터마이징, 누적 전적을 불러옵니다.
    /// </summary>
    private void LoadSavedPlayerData()
    {
        // 닉네임 복원 (없으면 무작위 기본 닉네임 부여)
        string savedName = PlayerPrefs.GetString(PREF_NICKNAME_KEY, "");
        if (string.IsNullOrWhiteSpace(savedName))
        {
            savedName = $"Runner_{UnityEngine.Random.Range(100, 999)}";
        }

        if (nicknameInput != null)
        {
            nicknameInput.text = savedName;
        }

        // 아바타 컬러·장식 복원 및 프리뷰 적용
        selectedColorIdx = PlayerPrefs.GetInt(PlayerCustomization.PREF_COLOR_KEY, 0);
        selectedAccIdx = PlayerPrefs.GetInt(PlayerCustomization.PREF_ACC_KEY, 0);
        ApplyPreviewAndHighlight();

        // 누적 전적 텍스트 갱신
        if (statsText != null)
        {
            int totalWins = PlayerPrefs.GetInt(PREF_TOTAL_WINS_KEY, 0);
            int totalCubes = PlayerPrefs.GetInt(PREF_TOTAL_CUBES_KEY, 0);
            statsText.text = $"누적 전적: {totalWins}승  |  총 반납 {totalCubes} 큐브";
        }
    }

    /// <summary>
    /// 컬러 버튼 클릭 시 호출되어 선택 색상을 변경하고 로컬에 저장합니다.
    /// </summary>
    public void SelectColor(int colorIdx)
    {
        selectedColorIdx = colorIdx;
        PlayerPrefs.SetInt(PlayerCustomization.PREF_COLOR_KEY, selectedColorIdx);
        PlayerPrefs.Save();
        ApplyPreviewAndHighlight();
    }

    /// <summary>
    /// 장식 버튼 클릭 시 호출되어 선택 장식을 변경하고 로컬에 저장합니다.
    /// </summary>
    public void SelectAccessory(int accIdx)
    {
        selectedAccIdx = accIdx;
        PlayerPrefs.SetInt(PlayerCustomization.PREF_ACC_KEY, selectedAccIdx);
        PlayerPrefs.Save();
        ApplyPreviewAndHighlight();
    }

    /// <summary>
    /// 중앙 3D 프리뷰 아바타에 외형을 즉시 반영하고, 선택된 버튼 크기를 강조합니다.
    /// </summary>
    private void ApplyPreviewAndHighlight()
    {
        if (avatarPreview != null)
        {
            avatarPreview.ApplyAppearance(selectedColorIdx, selectedAccIdx);
        }

        // 선택된 컬러 버튼만 살짝 키워 선택 상태를 직관적으로 표시
        if (colorButtons != null)
        {
            for (int i = 0; i < colorButtons.Length; i++)
            {
                if (colorButtons[i] == null) continue;
                colorButtons[i].transform.localScale = (i == selectedColorIdx) ? Vector3.one * 1.18f : Vector3.one;
            }
        }

        // 선택된 장식 버튼 배경색 강조
        if (accessoryButtons != null)
        {
            for (int i = 0; i < accessoryButtons.Length; i++)
            {
                if (accessoryButtons[i] == null) continue;
                Image img = accessoryButtons[i].GetComponent<Image>();
                if (img != null)
                {
                    img.color = (i == selectedAccIdx)
                        ? new Color(0.0f, 0.75f, 0.85f, 1f)
                        : new Color(0.22f, 0.26f, 0.35f, 1f);
                }
            }
        }
    }

    /// <summary>
    /// 방 진입 직전에 내 닉네임과 커스터마이징 정보를 Photon 네트워크 프로퍼티에 등록합니다.
    /// (방에 입장하면 다른 모든 PC에 자동 전파됩니다.)
    /// </summary>
    private void SyncLocalPlayerProfileToPhoton()
    {
        string finalName = (nicknameInput != null) ? nicknameInput.text.Trim() : "";
        if (string.IsNullOrEmpty(finalName))
        {
            finalName = $"Runner_{UnityEngine.Random.Range(100, 999)}";
        }

        // 닉네임 로컬 저장 및 Photon 서버 등록
        PlayerPrefs.SetString(PREF_NICKNAME_KEY, finalName);
        PlayerPrefs.Save();
        PhotonNetwork.NickName = finalName;

        // 커스터마이징 컬러·장식 인덱스를 Photon CustomProperties로 등록
        Hashtable customProps = new Hashtable
        {
            { PlayerCustomization.PROP_COLOR_INDEX, selectedColorIdx },
            { PlayerCustomization.PROP_ACC_INDEX, selectedAccIdx }
        };
        PhotonNetwork.LocalPlayer.SetCustomProperties(customProps);
    }

    /// <summary>
    /// [방 만들기] 버튼 클릭 처리
    /// </summary>
    public void OnClickCreateRoom()
    {
        if (!PhotonNetwork.IsConnectedAndReady) return;

        SyncLocalPlayerProfileToPhoton();

        string roomName = (roomNameInput != null) ? roomNameInput.text.Trim() : "";
        if (string.IsNullOrEmpty(roomName))
        {
            roomName = $"EchoRoom_{UnityEngine.Random.Range(100, 999)}";
        }

        SetRoomButtonsInteractable(false);
        UpdateStatus($"방 생성 중: {roomName}...", Color.cyan);

        RoomOptions options = new RoomOptions
        {
            MaxPlayers = MAX_PLAYERS,
            IsVisible = true,
            IsOpen = true
        };
        PhotonNetwork.CreateRoom(roomName, options);
    }

    /// <summary>
    /// [방 입장] 버튼 클릭 처리
    /// </summary>
    public void OnClickJoinRoom()
    {
        if (!PhotonNetwork.IsConnectedAndReady) return;

        string roomName = (roomNameInput != null) ? roomNameInput.text.Trim() : "";
        if (string.IsNullOrEmpty(roomName))
        {
            UpdateStatus("입장할 방 이름을 입력해 주세요.", new Color(1f, 0.45f, 0.45f));
            return;
        }

        SyncLocalPlayerProfileToPhoton();
        SetRoomButtonsInteractable(false);
        UpdateStatus($"방 입장 시도 중: {roomName}...", Color.cyan);
        PhotonNetwork.JoinRoom(roomName);
    }

    /// <summary>
    /// [빠른 참가] 버튼 클릭 처리 (입장 가능한 공개 방이 있으면 참여, 없으면 새로 생성)
    /// </summary>
    public void OnClickQuickJoin()
    {
        if (!PhotonNetwork.IsConnectedAndReady) return;

        SyncLocalPlayerProfileToPhoton();
        SetRoomButtonsInteractable(false);
        UpdateStatus("입장 가능한 방을 찾는 중...", Color.cyan);
        PhotonNetwork.JoinRandomRoom();
    }

    // =========================================================================
    // Photon PUN 2 네트워크 콜백 (서버 응답 시 자동 호출)
    // =========================================================================

    /// <summary>
    /// Photon 마스터 서버 연결 성공 시 호출됩니다.
    /// </summary>
    public override void OnConnectedToMaster()
    {
        UpdateStatus("서버 연결 완료 (Ready)", Color.green);
        SetRoomButtonsInteractable(true);
    }

    /// <summary>
    /// 방 생성 또는 입장에 성공했을 때 호출됩니다.
    /// </summary>
    public override void OnJoinedRoom()
    {
        UpdateStatus($"'{PhotonNetwork.CurrentRoom.Name}' 입장 성공! 이동 중...", Color.green);

        // 방장(MasterClient)이 게임 씬을 로드하면 AutomaticallySyncScene에 의해 모든 참가자가 함께 이동합니다.
        if (PhotonNetwork.IsMasterClient)
        {
            PhotonNetwork.LoadLevel(GAME_SCENE_NAME);
        }
    }

    /// <summary>
    /// 빠른 참가 시 빈 방이 하나도 없을 때 호출됩니다. 자동으로 새 공개 방을 만듭니다.
    /// </summary>
    public override void OnJoinRandomFailed(short returnCode, string message)
    {
        UpdateStatus("열린 방이 없어 새 방을 자동 생성합니다...", Color.yellow);
        string autoRoomName = $"EchoRoom_{UnityEngine.Random.Range(100, 999)}";
        RoomOptions options = new RoomOptions
        {
            MaxPlayers = MAX_PLAYERS,
            IsVisible = true,
            IsOpen = true
        };
        PhotonNetwork.CreateRoom(autoRoomName, options);
    }

    /// <summary>
    /// 지정한 방 이름 입장에 실패했을 때 호출됩니다.
    /// </summary>
    public override void OnJoinRoomFailed(short returnCode, string message)
    {
        UpdateStatus($"방 입장 실패: {message}", new Color(1f, 0.45f, 0.45f));
        SetRoomButtonsInteractable(true);
    }

    /// <summary>
    /// 동일한 이름의 방이 이미 존재하는 등 방 생성 실패 시 호출됩니다.
    /// </summary>
    public override void OnCreateRoomFailed(short returnCode, string message)
    {
        UpdateStatus($"방 생성 실패: {message}", new Color(1f, 0.45f, 0.45f));
        SetRoomButtonsInteractable(true);
    }

    /// <summary>
    /// 네트워크 연결이 끊겼을 때 호출됩니다.
    /// </summary>
    public override void OnDisconnected(DisconnectCause cause)
    {
        UpdateStatus($"서버 연결 끊김 ({cause}). 재접속을 시도합니다...", new Color(1f, 0.45f, 0.45f));
        SetRoomButtonsInteractable(false);
    }

    // =========================================================================
    // UI 보조 유틸리티 함수
    // =========================================================================

    private void SetRoomButtonsInteractable(bool interactable)
    {
        if (createRoomButton != null) createRoomButton.interactable = interactable;
        if (joinRoomButton != null) joinRoomButton.interactable = interactable;
        if (quickJoinButton != null) quickJoinButton.interactable = interactable;
    }

    private void UpdateStatus(string message, Color color)
    {
        if (statusText != null)
        {
            statusText.text = message;
            statusText.color = color;
        }
        Debug.Log($"[LobbyManager] {message}");
    }
}