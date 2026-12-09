using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.EventSystems;
using TMPro;
using Photon.Pun;

/// <summary>
/// [역할] 메타버스 소셜 채팅 및 감정표현(1~3)을 Photon RPC로 송수신하고,
/// 1) 좌하단 채팅 로그(최근 5줄) 갱신,
/// 2) 아바타 머리 위 월드 스페이스 닉네임 및 3초 유지 말풍선 제어(카메라 빌보드 포함),
/// 3) 채팅/감정표현 전송 시 EchoEmitter를 통한 반경 15m 대형 음파 발동
/// 을 통합 관리하는 UI/네트워크 컴포넌트입니다.
/// </summary>
[RequireComponent(typeof(PhotonView))]
public class ChatManager : MonoBehaviourPun
{
    /// <summary>
    /// 각 플레이어 아바타에 붙어 있는 월드 스페이스 닉네임·말풍선 UI 참조를 보관하는 내부 구조체입니다.
    /// </summary>
    private class OverheadDisplay
    {
        public Transform canvasTransform;
        public TMP_Text nicknameText;
        public GameObject bubbleRoot;
        public TMP_Text bubbleText;
        public PlayerCustomization customization;
        public float bubbleTimer;
    }

    [Header("좌하단 채팅 패널 UI 연결 (M4-2에서 드래그 연결)")]
    [Tooltip("최근 5줄 채팅 로그가 표시될 TextMeshPro 텍스트")]
    [SerializeField] private TMP_Text chatLogText;

    [Tooltip("Enter 키로 활성화되는 채팅 입력창")]
    [SerializeField] private TMP_InputField chatInputField;

    [Tooltip("감정표현 단축키 및 채팅 음파 쿨타임 안내 텍스트 (선택)")]
    [SerializeField] private TMP_Text emoteGuideText;

    [Header("채팅 및 말풍선 규칙 (기획서 3.2 · 7.2 기준)")]
    [Tooltip("좌하단 채팅창에 유지할 최대 메시지 줄 수")]
    [SerializeField] private int maxLogLines = 5;

    [Tooltip("아바타 머리 위 말풍선 유지 시간 (초)")]
    [SerializeField] private float bubbleDuration = 3.0f;

    [Tooltip("연타 도배 방지를 위한 최소 전송 간격 (초)")]
    [SerializeField] private float chatSendSpamDelay = 0.4f;

    [Header("감정표현 단축키 (1~3) 문구")]
    [SerializeField] private string emote1Taunt = "[도발] 여기 있다! 잡을 테면 잡아봐!";
    [SerializeField] private string emote2Help = "[도움] 이쪽 지원 요청!";
    [SerializeField] private string emote3Greet = "[인사] 반가워요! 좋은 승부 해봐요!";

    // === 내부 상태 및 캐시 ===
    private readonly Queue<string> logLines = new Queue<string>();
    private readonly Dictionary<int, OverheadDisplay> overheadByActor = new Dictionary<int, OverheadDisplay>();

    private PlayerController localPlayerController;
    private EchoEmitter localEchoEmitter;
    private PlayerCustomization localCustomization;

    private bool isTypingChat = false;
    private bool wasInputFocusedLastFrame = false;
    private int ignoreEnterUntilFrame = -1;
    private float lastSendTime = -10f;
    private float avatarScanTimer = 0f;

    private void Start()
    {
        // 채팅 입력창 포커스/전송 이벤트 연결
        if (chatInputField != null)
        {
            chatInputField.onSelect.AddListener(OnChatInputSelected);
            chatInputField.onDeselect.AddListener(OnChatInputDeselected);
            chatInputField.onSubmit.AddListener(OnChatInputSubmitted);
        }

        if (emoteGuideText != null)
        {
            emoteGuideText.text = "[Enter] 채팅  |  [1] 도발  [2] 도움  [3] 인사  (대형 음파 15m)";
        }

        RefreshChatLogUI();
        ScanAndBindPlayerOverheads();
    }

    private void Update()
    {
        // 1. 로컬 아바타 참조 확보 (스폰 지연 대응)
        EnsureLocalPlayerReferences();

        // 2. 주기적으로 새로 입장한 플레이어 아바타의 머리 위 UI를 탐색·등록 (0.5초 간격)
        avatarScanTimer += Time.deltaTime;
        if (avatarScanTimer >= 0.5f)
        {
            avatarScanTimer = 0f;
            ScanAndBindPlayerOverheads();
        }

        // 3. 채팅 입력 열기/닫기(Enter, Esc) 및 감정표현(1~3) 키 처리
        HandleChatAndEmoteInput();

        // 4. 활성화된 아바타 말풍선의 3초 타이머 차감
        UpdateBubbleTimers();

        // 5. 다음 프레임에서 Enter 중복 감지를 막기 위해 현재 포커스 상태 기록
        wasInputFocusedLastFrame = (chatInputField != null && chatInputField.isFocused);
    }

    private void LateUpdate()
    {
        // 모든 아바타의 월드 스페이스 닉네임·말풍선이 항상 카메라 정면을 바라보도록 빌보드 회전 적용
        Camera cam = Camera.main;
        if (cam == null) return;

        Quaternion camRot = cam.transform.rotation;

        foreach (var pair in overheadByActor)
        {
            OverheadDisplay display = pair.Value;
            if (display == null || display.canvasTransform == null) continue;

            display.canvasTransform.rotation = camRot;
        }
    }

    /// <summary>
    /// RoomPlayerSpawner가 생성한 본인 아바타의 핵심 컴포넌트를 찾아 캐싱합니다.
    /// </summary>
    private void EnsureLocalPlayerReferences()
    {
        if (localPlayerController != null && localEchoEmitter != null)
            return;

        GameObject localObj = RoomPlayerSpawner.LocalPlayerObject;
        if (localObj == null) return;

        localPlayerController = localObj.GetComponent<PlayerController>();
        localEchoEmitter = localObj.GetComponent<EchoEmitter>();
        localCustomization = localObj.GetComponent<PlayerCustomization>();
    }

    /// <summary>
    /// Unity 6 표준 API(FindObjectsByType)로 씬 내 모든 플레이어 아바타를 조회하여
    /// OverheadCanvas(닉네임·말풍선)를 ActorNumber 기준으로 자동 연결합니다.
    /// </summary>
    private void ScanAndBindPlayerOverheads()
    {
        // 퇴장하여 파괴된 아바타 항목 정리
        List<int> staleActors = null;
        foreach (var pair in overheadByActor)
        {
            if (pair.Value == null || pair.Value.canvasTransform == null)
            {
                if (staleActors == null) staleActors = new List<int>();
                staleActors.Add(pair.Key);
            }
        }
        if (staleActors != null)
        {
            foreach (int actorId in staleActors)
            {
                overheadByActor.Remove(actorId);
            }
        }

        // 현재 씬에 존재하는 모든 플레이어 아바타 탐색
        PlayerController[] players = FindObjectsByType<PlayerController>(FindObjectsSortMode.None);
        foreach (PlayerController pc in players)
        {
            if (pc == null || pc.photonView == null || pc.photonView.Owner == null)
                continue;

            int actorNum = pc.photonView.Owner.ActorNumber;

            if (!overheadByActor.TryGetValue(actorNum, out OverheadDisplay display) || display.canvasTransform == null)
            {
                Transform overheadTf = pc.transform.Find("OverheadCanvas");
                if (overheadTf == null) continue;

                Transform nickTf = overheadTf.Find("Text_Nickname");
                Transform bubbleRootTf = overheadTf.Find("Bubble_Root");
                Transform bubbleTextTf = (bubbleRootTf != null) ? bubbleRootTf.Find("Text_Bubble") : null;

                display = new OverheadDisplay
                {
                    canvasTransform = overheadTf,
                    nicknameText = (nickTf != null) ? nickTf.GetComponent<TMP_Text>() : null,
                    bubbleRoot = (bubbleRootTf != null) ? bubbleRootTf.gameObject : null,
                    bubbleText = (bubbleTextTf != null) ? bubbleTextTf.GetComponent<TMP_Text>() : null,
                    customization = pc.GetComponent<PlayerCustomization>(),
                    bubbleTimer = 0f
                };

                // 초기에는 말풍선을 숨기고 닉네임만 표시
                if (display.bubbleRoot != null)
                {
                    display.bubbleRoot.SetActive(false);
                }

                overheadByActor[actorNum] = display;
            }

            // 닉네임 문자열 및 플레이어 네온 컬러 동기화 유지
            if (display.nicknameText != null)
            {
                string nick = string.IsNullOrEmpty(pc.photonView.Owner.NickName)
                    ? $"Player {actorNum}"
                    : pc.photonView.Owner.NickName;

                display.nicknameText.text = nick;

                if (display.customization != null)
                {
                    display.nicknameText.color = display.customization.CurrentNeonColor;
                }
            }
        }
    }

    /// <summary>
    /// Enter(채팅 열기/전송), Esc(입력 취소), 1~3(감정표현 외치기) 키 입력을 처리합니다.
    /// </summary>
    private void HandleChatAndEmoteInput()
    {
        // 1. 채팅 입력창이 열려 있는 동안 ESC 키를 누르면 입력을 취소하고 이동 잠금 해제
        if (isTypingChat)
        {
            if (Input.GetKeyDown(KeyCode.Escape))
            {
                CloseChatInput(true);
            }
            return;
        }

        // 2. 직전 프레임에 Enter로 전송을 마친 경우 같은 프레임에 다시 열리지 않도록 방지
        if (Time.frameCount <= ignoreEnterUntilFrame)
            return;

        // 3. Enter 키로 채팅 입력창 활성화
        bool enterPressed = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter);
        if (enterPressed && !wasInputFocusedLastFrame && chatInputField != null)
        {
            OpenChatInput();
            return;
        }

        // 4. 채팅 중이 아닐 때 1 / 2 / 3 단축키로 즉시 감정표현 전송 + 15m 대형 음파 발동
        if (Input.GetKeyDown(KeyCode.Alpha1) || Input.GetKeyDown(KeyCode.Keypad1))
        {
            SendPlayerMessage(emote1Taunt);
        }
        else if (Input.GetKeyDown(KeyCode.Alpha2) || Input.GetKeyDown(KeyCode.Keypad2))
        {
            SendPlayerMessage(emote2Help);
        }
        else if (Input.GetKeyDown(KeyCode.Alpha3) || Input.GetKeyDown(KeyCode.Keypad3))
        {
            SendPlayerMessage(emote3Greet);
        }
    }

    /// <summary>
    /// 채팅 입력창을 열고 포커스를 부여하며, 이동(WASD)·음파(Space) 입력을 잠급니다.
    /// </summary>
    private void OpenChatInput()
    {
        if (chatInputField == null) return;

        isTypingChat = true;
        SetLocalGameplayInputLocked(true);
        chatInputField.ActivateInputField();
        chatInputField.Select();
    }

    /// <summary>
    /// 채팅 입력창 포커스를 해제하고 게임플레이 조작을 다시 활성화합니다.
    /// </summary>
    private void CloseChatInput(bool clearText)
    {
        isTypingChat = false;
        ignoreEnterUntilFrame = Time.frameCount + 2;

        if (chatInputField != null)
        {
            if (clearText)
            {
                chatInputField.text = string.Empty;
            }
            chatInputField.DeactivateInputField();
        }

        if (EventSystem.current != null)
        {
            EventSystem.current.SetSelectedGameObject(null);
        }

        SetLocalGameplayInputLocked(false);
    }

    private void OnChatInputSelected(string _)
    {
        isTypingChat = true;
        SetLocalGameplayInputLocked(true);
    }

    private void OnChatInputDeselected(string _)
    {
        isTypingChat = false;
        SetLocalGameplayInputLocked(false);
    }

    /// <summary>
    /// TMP_InputField 안에서 Enter를 눌러 제출했을 때 자동 호출됩니다.
    /// </summary>
    private void OnChatInputSubmitted(string submittedText)
    {
        string trimmed = submittedText != null ? submittedText.Trim() : string.Empty;
        if (!string.IsNullOrEmpty(trimmed))
        {
            SendPlayerMessage(trimmed);
        }

        CloseChatInput(true);
    }

    /// <summary>
    /// 채팅 입력 중 WASD 이동이나 Space 음파가 동시에 오작동하지 않도록 로컬 컨트롤러를 잠급니다.
    /// </summary>
    private void SetLocalGameplayInputLocked(bool locked)
    {
        EnsureLocalPlayerReferences();

        if (localPlayerController != null)
            localPlayerController.SetInputLocked(locked);

        if (localEchoEmitter != null)
            localEchoEmitter.SetInputLocked(locked);
    }

    /// <summary>
    /// 로컬 플레이어의 채팅/감정표현을 Photon RPC로 방 전체에 전송하고,
    /// EchoEmitter의 15m 대형 음파(쿨타임 4초)를 연동 발동합니다.
    /// </summary>
    public void SendPlayerMessage(string rawMessage)
    {
        if (!PhotonNetwork.InRoom) return;
        if (Time.time - lastSendTime < chatSendSpamDelay) return;

        string message = rawMessage.Trim();
        if (string.IsNullOrEmpty(message)) return;

        // 말풍선 UI 넘침 방지를 위해 최대 40자로 제한
        if (message.Length > 40)
        {
            message = message.Substring(0, 40);
        }

        lastSendTime = Time.time;
        EnsureLocalPlayerReferences();

        // 1. 메타버스 심리전 핵심 기믹: 채팅/감정표현 전송 시 반경 15m 대형 음파 발동 (4초 쿨타임 적용)
        bool echoFired = (localEchoEmitter != null) && localEchoEmitter.TryEmitChatEcho();

        // 2. 발신자 정보 추출
        int actorNum = PhotonNetwork.LocalPlayer.ActorNumber;
        string senderName = string.IsNullOrEmpty(PhotonNetwork.NickName)
            ? $"Player {actorNum}"
            : PhotonNetwork.NickName;

        Color neonColor = (localCustomization != null)
            ? localCustomization.CurrentNeonColor
            : Color.cyan;

        // 3. 모든 참가자에게 채팅 텍스트 + 말풍선 동기화 RPC 전송
        photonView.RPC(
            nameof(RPC_ReceiveChatMessage),
            RpcTarget.All,
            actorNum,
            senderName,
            message,
            neonColor.r,
            neonColor.g,
            neonColor.b,
            echoFired
        );
    }

    /// <summary>
    /// [네트워크 RPC] 방 안의 모든 클라이언트에서 채팅 로그 추가와 발신자 머리 위 말풍선 표시를 동시 실행합니다.
    /// </summary>
    [PunRPC]
    private void RPC_ReceiveChatMessage(int senderActorNum, string senderName, string message, float r, float g, float b, bool echoFired)
    {
        // 1. 좌하단 채팅창 로그에 네온 색상 닉네임과 메시지 추가 (최근 5줄 유지)
        Color senderColor = new Color(r, g, b, 1f);
        string hexColor = ColorUtility.ToHtmlStringRGB(senderColor);
        string waveTag = echoFired ? " <color=#FFE066>[음파 15m]</color>" : "";
        string formattedLine = $"<color=#{hexColor}><b>{senderName}</b></color>: {message}{waveTag}";

        EnqueueLogLine(formattedLine);

        // 2. 발신자 아바타 머리 위 말풍선 3초 표시
        if (!overheadByActor.ContainsKey(senderActorNum))
        {
            ScanAndBindPlayerOverheads();
        }

        if (overheadByActor.TryGetValue(senderActorNum, out OverheadDisplay display) && display != null)
        {
            if (display.bubbleText != null)
            {
                display.bubbleText.text = message;
            }

            if (display.bubbleRoot != null)
            {
                display.bubbleRoot.SetActive(true);
            }

            display.bubbleTimer = bubbleDuration;
        }
    }

    /// <summary>
    /// [외부 시스템 연동용] M5 GameManager 등에서 시스템 안내 메시지를 채팅창에 출력할 때 호출합니다.
    /// </summary>
    public void AddSystemMessage(string systemMessage)
    {
        string formattedLine = $"<color=#7CE8FF><b>[시스템]</b></color> {systemMessage}";
        EnqueueLogLine(formattedLine);
    }

    /// <summary>
    /// 최근 maxLogLines(5줄)만 유지하도록 큐에 줄을 추가하고 UI를 갱신합니다.
    /// </summary>
    private void EnqueueLogLine(string line)
    {
        logLines.Enqueue(line);
        while (logLines.Count > maxLogLines)
        {
            logLines.Dequeue();
        }
        RefreshChatLogUI();
    }

    private void RefreshChatLogUI()
    {
        if (chatLogText == null) return;

        StringBuilder sb = new StringBuilder();
        foreach (string line in logLines)
        {
            sb.AppendLine(line);
        }
        chatLogText.text = sb.ToString().TrimEnd();
    }

    /// <summary>
    /// 아바타 머리 위 말풍선 표시 시간을 차감하고 3초가 지나면 자동으로 숨깁니다.
    /// </summary>
    private void UpdateBubbleTimers()
    {
        foreach (var pair in overheadByActor)
        {
            OverheadDisplay display = pair.Value;
            if (display == null || display.bubbleTimer <= 0f) continue;

            display.bubbleTimer -= Time.deltaTime;
            if (display.bubbleTimer <= 0f)
            {
                display.bubbleTimer = 0f;
                if (display.bubbleRoot != null)
                {
                    display.bubbleRoot.SetActive(false);
                }
            }
        }
    }
}