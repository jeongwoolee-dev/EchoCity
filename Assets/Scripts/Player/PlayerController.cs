using System;
using UnityEngine;
using Photon.Pun;

/// <summary>
/// [역할] 플레이어 아바타의 이동(WASD/방향키), 회전, 대시(Shift/우클릭),
/// 스턴 및 큐브 보유 이속 페널티, 그리고 로컬 플레이어 전용 탑다운 추적 카메라를 담당하는 컴포넌트입니다.
/// 네트워크 권한(photonView.IsMine)을 분기하여 본인 아바타만 직접 조작하고,
/// 다른 참가자의 아바타는 PhotonTransformView의 보간 위치에 맡깁니다.
/// </summary>
[RequireComponent(typeof(Rigidbody))]
[RequireComponent(typeof(PhotonView))]
public class PlayerController : MonoBehaviourPun
{
    [Header("이동 및 회전 수치 (기획서 4.2 기준)")]
    [Tooltip("기본 이동 속도 (m/s)")]
    [SerializeField] private float baseMoveSpeed = 6.0f;

    [Tooltip("데이터 큐브 보유 시 이동 속도 (기본 속도의 85% = 5.1 m/s)")]
    [SerializeField] private float cubeCarrySpeed = 5.1f;

    [Tooltip("이동 방향으로 몸을 돌리는 초당 회전 각도 (deg/s)")]
    [SerializeField] private float rotateSpeed = 720f;

    [Header("대시 수치 (기획서 3.3 기준)")]
    [Tooltip("대시 중 순간 이동 속도 (m/s)")]
    [SerializeField] private float dashSpeed = 15.0f;

    [Tooltip("대시 지속 시간 (초)")]
    [SerializeField] private float dashDuration = 0.25f;

    [Tooltip("대시 재사용 대기 시간 (초)")]
    [SerializeField] private float dashCooldown = 4.0f;

    [Header("탑다운 쿼터뷰 추적 카메라 설정")]
    [Tooltip("플레이어 위치 기준 카메라 오프셋 (높이 Y, 뒤쪽 거리 Z)")]
    [SerializeField] private Vector3 cameraOffset = new Vector3(0f, 16f, -11f);

    [Tooltip("고정 쿼터뷰 카메라 각도")]
    [SerializeField] private Vector3 cameraEulerAngles = new Vector3(55f, 0f, 0f);

    [Tooltip("카메라가 플레이어를 따라가는 부드러움 정도")]
    [SerializeField] private float cameraFollowSmooth = 10f;

    // === 내부 컴포넌트 참조 ===
    private Rigidbody rb;
    private Transform mainCameraTransform;

    // === 입력 및 상태 변수 ===
    private Vector3 moveInputDir;       // 정규화된 수평 이동 입력 벡터
    private Vector3 dashDir;            // 대시 발동 시 고정되는 전진 방향
    private float dashTimeRemaining;    // 남은 대시 지속 시간
    private float dashCooldownTimer;    // 남은 대시 쿨타임
    private float stunTimeRemaining;    // 남은 스턴 시간 (0보다 크면 이동·대시 불가)

    // === 외부 시스템(큐브·아이템·채팅) 연동용 상태 ===
    private bool isHoldingCube = false;
    private float itemSpeedMultiplier = 1.0f; // 사일런트 부츠(+20% = 1.2f) 등 버프 배율
    private bool isInputLocked = false;       // 채팅 입력 중이거나 결과창일 때 이동 잠금

    // === 타 스크립트(EchoEmitter, HUDManager, CubeManager)가 구독할 이벤트 및 프로퍼티 ===
    public event Action<Vector3> OnDashStarted;          // M3-3: 대시 시 반경 6m 음파 발생용
    public event Action<PhotonView> OnDashHitOtherPlayer; // M5: 대시 충돌 시 큐브 강탈 판정용

    public bool IsMoving => moveInputDir.sqrMagnitude > 0.01f && !IsStunned && !isInputLocked;
    public bool IsDashing => dashTimeRemaining > 0f;
    public bool IsStunned => stunTimeRemaining > 0f;
    public bool IsHoldingCube => isHoldingCube;
    public float DashCooldownRemaining => Mathf.Max(0f, dashCooldownTimer);
    public float DashCooldownDuration => dashCooldown;

    private void Awake()
    {
        rb = GetComponent<Rigidbody>();

        // 물리 이동 시 화면 떨림을 막기 위해 보간(Interpolate) 활성화
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.collisionDetectionMode = CollisionDetectionMode.Continuous;
    }

    private void Start()
    {
        // 네트워크 소유권 분기:
        // 다른 PC의 아바타는 로컬 물리 연산이 네트워크 위치 동기화와 충돌하지 않도록 Kinematic으로 전환
        if (!photonView.IsMine)
        {
            rb.isKinematic = true;
            return;
        }

        // 로컬 플레이어 본인이라면 메인 카메라를 찾아 초기 쿼터뷰 각도로 배치
        if (Camera.main != null)
        {
            mainCameraTransform = Camera.main.transform;
            mainCameraTransform.rotation = Quaternion.Euler(cameraEulerAngles);
            mainCameraTransform.position = transform.position + cameraOffset;
        }
    }

    private void Update()
    {
        // 본인 아바타가 아니면 입력을 절대 처리하지 않음
        if (!photonView.IsMine)
            return;

        UpdateTimers();
        HandleInput();
    }

    private void FixedUpdate()
    {
        // 물리 속도(linearVelocity) 제어는 본인 아바타만 FixedUpdate에서 처리
        if (!photonView.IsMine)
            return;

        ApplyMovementAndRotation();
    }

    private void LateUpdate()
    {
        // 아바타 이동이 모두 끝난 직후 카메라를 부드럽게 추적 (떨림 방지)
        if (!photonView.IsMine)
            return;

        UpdateFollowCamera();
    }

    /// <summary>
    /// 대시 지속시간, 대시 쿨타임, 스턴 잔여 시간을 매 프레임 차감합니다.
    /// </summary>
    private void UpdateTimers()
    {
        if (dashCooldownTimer > 0f)
            dashCooldownTimer = Mathf.Max(0f, dashCooldownTimer - Time.deltaTime);

        if (dashTimeRemaining > 0f)
            dashTimeRemaining = Mathf.Max(0f, dashTimeRemaining - Time.deltaTime);

        if (stunTimeRemaining > 0f)
            stunTimeRemaining = Mathf.Max(0f, stunTimeRemaining - Time.deltaTime);
    }

    /// <summary>
    /// 키보드(WASD/방향키) 이동 입력과 Shift/마우스 우클릭 대시 입력을 감지합니다.
    /// </summary>
    private void HandleInput()
    {
        // 스턴 상태이거나 채팅/결과창 등으로 입력이 잠겨 있으면 이동 정지
        if (IsStunned || isInputLocked)
        {
            moveInputDir = Vector3.zero;
            return;
        }

        // Active Input Handling = Both 기준 표준 입력 처리
        float h = Input.GetAxisRaw("Horizontal"); // A/D 또는 좌/우 방향키
        float v = Input.GetAxisRaw("Vertical");   // W/S 또는 상/하 방향키

        Vector3 rawInput = new Vector3(h, 0f, v);
        moveInputDir = (rawInput.sqrMagnitude > 0.01f) ? rawInput.normalized : Vector3.zero;

        // 대시 입력: 좌측 Shift 또는 마우스 우클릭 (쿨타임 종료 및 대시 중이 아닐 때만 발동)
        bool dashPressed = Input.GetKeyDown(KeyCode.LeftShift) || Input.GetMouseButtonDown(1);
        if (dashPressed && !IsDashing && dashCooldownTimer <= 0f)
        {
            StartDash();
        }
    }

    /// <summary>
    /// 전방으로 순간 가속하는 대시를 시작합니다.
    /// </summary>
    private void StartDash()
    {
        // 이동 키를 누르고 있으면 입력 방향으로, 멈춰 있으면 현재 아바타가 바라보는 정면으로 대시
        dashDir = (moveInputDir.sqrMagnitude > 0.01f) ? moveInputDir : transform.forward;
        dashDir.y = 0f;
        dashDir.Normalize();

        // 대시 시작 즉시 해당 방향을 바라보도록 회전 정렬
        if (dashDir.sqrMagnitude > 0.01f)
        {
            transform.rotation = Quaternion.LookRotation(dashDir);
        }

        dashTimeRemaining = dashDuration;
        dashCooldownTimer = dashCooldown;

        // M3-3(EchoEmitter)에서 구독해 반경 6.0m 대시 음파를 생성할 수 있도록 이벤트 알림
        OnDashStarted?.Invoke(transform.position);
    }

    /// <summary>
    /// Unity 6 표준 API(Rigidbody.linearVelocity)를 사용해 물리 이동과 회전을 적용합니다.
    /// </summary>
    private void ApplyMovementAndRotation()
    {
        // 1. 스턴 중에는 즉시 완전 정지
        if (IsStunned)
        {
            rb.linearVelocity = Vector3.zero;
            return;
        }

        // 2. 대시 중에는 고정 방향으로 순간 가속(15.0 m/s)
        if (IsDashing)
        {
            rb.linearVelocity = dashDir * dashSpeed;
            return;
        }

        // 3. 일반 이동: 큐브 보유 여부에 따른 기본 속도에 아이템 속도 배율 적용
        float currentBaseSpeed = isHoldingCube ? cubeCarrySpeed : baseMoveSpeed;
        float finalSpeed = currentBaseSpeed * itemSpeedMultiplier;

        rb.linearVelocity = moveInputDir * finalSpeed;

        // 4. 이동 입력이 있을 때 초당 720도 속도로 부드럽게 진행 방향 바라보기
        if (moveInputDir.sqrMagnitude > 0.01f)
        {
            Quaternion targetRot = Quaternion.LookRotation(moveInputDir);
            Quaternion nextRot = Quaternion.RotateTowards(
                rb.rotation,
                targetRot,
                rotateSpeed * Time.fixedDeltaTime
            );
            rb.MoveRotation(nextRot);
        }
    }

    /// <summary>
    /// 메인 카메라가 본인 아바타를 고정 쿼터뷰 각도로 부드럽게 따라가도록 갱신합니다.
    /// </summary>
    private void UpdateFollowCamera()
    {
        if (mainCameraTransform == null)
        {
            if (Camera.main == null) return;
            mainCameraTransform = Camera.main.transform;
        }

        Vector3 desiredPos = transform.position + cameraOffset;
        mainCameraTransform.position = Vector3.Lerp(
            mainCameraTransform.position,
            desiredPos,
            cameraFollowSmooth * Time.deltaTime
        );
        mainCameraTransform.rotation = Quaternion.Euler(cameraEulerAngles);
    }

    /// <summary>
    /// 대시 중 다른 플레이어와 부딪혔을 때 강탈 판정을 위해 이벤트를 발생시킵니다. (M5 CubeManager 연동)
    /// </summary>
    private void OnCollisionEnter(Collision collision)
    {
        if (!photonView.IsMine || !IsDashing)
            return;

        if (!collision.gameObject.CompareTag("Player"))
            return;

        PhotonView otherView = collision.gameObject.GetComponent<PhotonView>();
        if (otherView != null && otherView != photonView)
        {
            OnDashHitOtherPlayer?.Invoke(otherView);
        }
    }

    // =========================================================================
    // 외부 시스템 연동용 공개 함수 및 네트워크 RPC
    // =========================================================================

    /// <summary>
    /// 데이터 큐브 보유 여부를 설정해 이동 속도 페널티(6.0 -> 5.1 m/s)를 반영합니다.
    /// </summary>
    public void SetHoldingCube(bool holding)
    {
        isHoldingCube = holding;
    }

    /// <summary>
    /// 아이템 효과(예: 사일런트 부츠 1.2배)에 의한 이동 속도 배율을 설정합니다.
    /// </summary>
    public void SetSpeedMultiplier(float multiplier)
    {
        itemSpeedMultiplier = Mathf.Max(0.1f, multiplier);
    }

    /// <summary>
    /// 채팅창 입력 중이거나 결과창일 때 키보드 이동을 일시 잠금/해제합니다.
    /// </summary>
    public void SetInputLocked(bool locked)
    {
        isInputLocked = locked;
        if (locked)
        {
            moveInputDir = Vector3.zero;
        }
    }

    /// <summary>
    /// 경기 시작 시 지정 스폰 포인트로 아바타를 즉시 이동시키고 상태를 초기화합니다.
    /// </summary>
    public void TeleportTo(Vector3 targetPosition, Quaternion targetRotation)
    {
        if (!photonView.IsMine) return;

        dashTimeRemaining = 0f;
        stunTimeRemaining = 0f;
        moveInputDir = Vector3.zero;

        if (rb != null)
        {
            rb.linearVelocity = Vector3.zero;
            rb.position = targetPosition;
            rb.rotation = targetRotation;
        }
        else
        {
            transform.SetPositionAndRotation(targetPosition, targetRotation);
        }
    }

    /// <summary>
    /// [네트워크 RPC] 대시 강탈(1.0초) 또는 AI 경비 드론 충돌(1.5초) 시 대상 플레이어를 스턴시킵니다.
    /// </summary>
    [PunRPC]
    public void RPC_ApplyStun(float duration)
    {
        // 실제 물리 정지와 스턴 타이머는 해당 아바타 소유자 PC에서 적용
        if (!photonView.IsMine) return;

        stunTimeRemaining = Mathf.Max(stunTimeRemaining, duration);
        dashTimeRemaining = 0f;
        moveInputDir = Vector3.zero;

        if (rb != null)
        {
            rb.linearVelocity = Vector3.zero;
        }

        Debug.Log($"[PlayerController] 스턴 적용: {duration:F1}초");
    }
}