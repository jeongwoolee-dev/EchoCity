using UnityEngine;
using UnityEngine.UI;
using TMPro;
using Photon.Pun;

/// <summary>
/// [역할] 맵 정중앙(0, 0, 0)의 전송 포털 구역(반경 3.0m)을 관리하는 컴포넌트입니다.
/// 데이터 큐브를 보유한 로컬 플레이어가 포털 내부에 1.5초간 머무르면
/// 월드 스페이스 원형 게이지(0% -> 100%)를 채우고, 완료 시 CubeManager를 통해
/// MasterClient에 반납 승인(+1점)을 요청합니다.
/// 도중 포털을 벗어나거나 스턴·강탈로 큐브를 잃으면 진행 게이지를 즉시 초기화합니다.
/// </summary>
public class PortalZone : MonoBehaviour
{
    [Header("포털 반납 규칙 수치 (기획서 3.3 기준)")]
    [Tooltip("중앙 포털 판정 반경 (m)")]
    [SerializeField] private float portalRadius = 3.0f;

    [Tooltip("포털 안에서 머물러야 하는 반납 완료 시간 (초)")]
    [SerializeField] private float deliverDuration = 1.5f;

    [Tooltip("반납 완료 후 '반납 완료!' 안내 문구를 잠시 유지할 시간 (초)")]
    [SerializeField] private float completeBannerDuration = 0.9f;

    [Header("월드 스페이스 원형 게이지 UI 연결 (Inspector 연결)")]
    [Tooltip("포털 위에 떠 있는 World Space Canvas (카메라 정면을 바라보도록 빌보드 회전)")]
    [SerializeField] private Transform gaugeCanvasTransform;

    [Tooltip("게이지 전체를 켜고 끌 루트 오브젝트 (평소에는 숨김)")]
    [SerializeField] private GameObject gaugeRoot;

    [Tooltip("Image Type이 Filled (Radial 360)로 설정된 원형 게이지 Image")]
    [SerializeField] private Image radialFillImage;

    [Tooltip("진행률(%) 또는 완료 문구를 표시할 텍스트")]
    [SerializeField] private TMP_Text progressText;

    [Header("게이지 색상 연출")]
    [SerializeField] private Color chargingColor = new Color(0.0f, 0.95f, 1.0f, 1.0f);  // 전송 중 시안 네온
    [SerializeField] private Color completedColor = new Color(0.22f, 1.0f, 0.35f, 1.0f); // 반납 완료 라임 네온

    // === 내부 상태 변수 ===
    private PlayerController localPlayerController;
    private float deliverTimer = 0f;
    private bool waitingForMasterConfirm = false;
    private float confirmTimeoutTimer = 0f;
    private float completeBannerTimer = 0f;

    private void Start()
    {
        // 초기에는 게이지 UI를 숨긴 상태로 시작
        HideGaugeImmediate();
    }

    private void Update()
    {
        // 1. 반납 완료 직후 '반납 완료! +1' 피드백 연출 타이머 처리
        if (completeBannerTimer > 0f)
        {
            completeBannerTimer -= Time.deltaTime;
            if (completeBannerTimer <= 0f)
            {
                HideGaugeImmediate();
            }
            return;
        }

        // 2. 본 경기(Playing) 상태가 아니거나 방에 접속 중이 아니면 게이지 초기화
        if (!PhotonNetwork.InRoom ||
            GameManager.Instance == null ||
            GameManager.Instance.CurrentState != GameState.Playing ||
            CubeManager.Instance == null)
        {
            ResetDeliveryProgress();
            return;
        }

        // 3. 로컬 플레이어 아바타 참조 확보
        if (!EnsureLocalPlayer())
        {
            ResetDeliveryProgress();
            return;
        }

        int localActor = PhotonNetwork.LocalPlayer.ActorNumber;
        bool isHoldingCube = CubeManager.Instance.IsActorHoldingCube(localActor);

        // 4. MasterClient의 반납 승인(RPC_ConfirmDeliverCube)을 기다리는 중일 때의 처리
        if (waitingForMasterConfirm)
        {
            // 방장 승인이 반영되어 내 보유 큐브가 사라졌다면 반납 완료 연출 표시
            if (!isHoldingCube)
            {
                ShowCompleteBanner();
                return;
            }

            // 네트워크 지연 대비 안전 타임아웃 (1.2초 후 재시도 가능하도록 해제)
            confirmTimeoutTimer += Time.deltaTime;
            if (confirmTimeoutTimer >= 1.2f)
            {
                ResetDeliveryProgress();
            }
            return;
        }

        // 5. 반납 진행 필수 조건 확인: 큐브 보유 + 스턴 아님 + 포털 반경 3.0m 내부
        bool isInsidePortal = IsLocalPlayerInsidePortal();
        bool canCharge = isHoldingCube && !localPlayerController.IsStunned && isInsidePortal;

        if (!canCharge)
        {
            // 도중 포털을 벗어나거나 스턴에 걸리거나 강탈당하면 즉시 진행도 0%로 초기화
            if (deliverTimer > 0f || (gaugeRoot != null && gaugeRoot.activeSelf))
            {
                ResetDeliveryProgress();
            }
            return;
        }

        // 6. 1.5초 반납 게이지 누적 및 UI 갱신
        deliverTimer += Time.deltaTime;
        float progress = Mathf.Clamp01(deliverTimer / deliverDuration);
        UpdateChargingUI(progress);

        // 7. 1.5초 달성 시 CubeManager를 통해 MasterClient에 반납 승인 요청 전송
        if (deliverTimer >= deliverDuration)
        {
            waitingForMasterConfirm = true;
            confirmTimeoutTimer = 0f;
            CubeManager.Instance.RequestDeliverLocalCube();
        }
    }

    private void LateUpdate()
    {
        // 월드 스페이스 원형 게이지가 항상 메인 카메라를 정면으로 바라보도록 빌보드 회전 적용
        if (gaugeCanvasTransform == null) return;
        if (Camera.main == null) return;

        gaugeCanvasTransform.rotation = Camera.main.transform.rotation;
    }

    /// <summary>
    /// RoomPlayerSpawner가 생성한 본인 아바타의 PlayerController를 캐싱합니다.
    /// </summary>
    private bool EnsureLocalPlayer()
    {
        if (localPlayerController != null)
            return true;

        GameObject localObj = RoomPlayerSpawner.LocalPlayerObject;
        if (localObj == null) return false;

        localPlayerController = localObj.GetComponent<PlayerController>();
        return localPlayerController != null;
    }

    /// <summary>
    /// 로컬 아바타가 수평(XZ) 거리 기준으로 포털 반경(3.0m) 안에 있는지 판정합니다.
    /// </summary>
    private bool IsLocalPlayerInsidePortal()
    {
        Vector3 diff = localPlayerController.transform.position - transform.position;
        diff.y = 0f;
        return diff.sqrMagnitude <= (portalRadius * portalRadius);
    }

    /// <summary>
    /// 반납 진행 중 원형 게이지(0% -> 100%)와 퍼센트 텍스트를 갱신합니다.
    /// </summary>
    private void UpdateChargingUI(float progress01)
    {
        if (gaugeRoot != null && !gaugeRoot.activeSelf)
        {
            gaugeRoot.SetActive(true);
        }

        if (radialFillImage != null)
        {
            radialFillImage.color = chargingColor;
            radialFillImage.fillAmount = progress01;
        }

        if (progressText != null)
        {
            int percent = Mathf.RoundToInt(progress01 * 100f);
            progressText.text = $"전송 중\n{percent}%";
            progressText.color = Color.white;
        }
    }

    /// <summary>
    /// 반납 승인 완료 직후 잠시 동안 성공 피드백을 표시합니다.
    /// </summary>
    private void ShowCompleteBanner()
    {
        deliverTimer = 0f;
        waitingForMasterConfirm = false;
        confirmTimeoutTimer = 0f;
        completeBannerTimer = completeBannerDuration;

        if (gaugeRoot != null)
        {
            gaugeRoot.SetActive(true);
        }

        if (radialFillImage != null)
        {
            radialFillImage.color = completedColor;
            radialFillImage.fillAmount = 1f;
        }

        if (progressText != null)
        {
            progressText.text = "반납 완료!\n+1점";
            progressText.color = completedColor;
        }
    }

    /// <summary>
    /// 이탈·스턴·강탈 등으로 반납이 취소되었을 때 게이지를 즉시 0으로 되돌리고 숨깁니다.
    /// </summary>
    private void ResetDeliveryProgress()
    {
        deliverTimer = 0f;
        waitingForMasterConfirm = false;
        confirmTimeoutTimer = 0f;
        HideGaugeImmediate();
    }

    private void HideGaugeImmediate()
    {
        if (radialFillImage != null)
        {
            radialFillImage.fillAmount = 0f;
        }

        if (gaugeRoot != null && gaugeRoot.activeSelf)
        {
            gaugeRoot.SetActive(false);
        }
    }

    /// <summary>
    /// Scene 뷰에서 포털 반납 반경(3.0m)을 시각적으로 쉽게 확인할 수 있도록 가이드 선을 그립니다.
    /// </summary>
    private void OnDrawGizmosSelected()
    {
        Gizmos.color = Color.cyan;
        Gizmos.DrawWireSphere(transform.position, portalRadius);
    }
}