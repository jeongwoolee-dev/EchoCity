using UnityEngine;
using Photon.Pun;
using Photon.Realtime;
using Hashtable = ExitGames.Client.Photon.Hashtable; // System.Collections.Hashtable과의 충돌 방지

/// <summary>
/// [역할] 플레이어 아바타의 외형(네온 코어 컬러 6종, 머리 장식 3종)을 적용하고
/// Photon CustomProperties 및 RPC를 통해 모든 참가자 화면에 동일하게 동기화하는 컴포넌트입니다.
/// 로비 씬의 3D 회전 미리보기 아바타와 인게임 멀티플레이어 아바타 양쪽에서 공용으로 사용합니다.
/// </summary>
public class PlayerCustomization : MonoBehaviourPunCallbacks
{
    // === 네트워크 커스텀 프로퍼티 및 로컬 저장용 키 상수 ===
    // LobbyManager, EchoEmitter 등 다른 스크립트에서도 동일한 키를 참조하기 위해 상수로 선언합니다.
    public const string PROP_COLOR_INDEX = "EchoColorIdx";
    public const string PROP_ACC_INDEX = "EchoAccIdx";
    public const string PREF_COLOR_KEY = "EchoCity_ColorIdx";
    public const string PREF_ACC_KEY = "EchoCity_AccIdx";

    /// <summary>
    /// 기획서 4.2에 정의된 네온 코어 컬러 6종 팔레트
    /// (0: 시안, 1: 마젠타, 2: 라임, 3: 오렌지, 4: 퍼플, 5: 화이트)
    /// </summary>
    public static readonly Color[] NeonPalette = new Color[]
    {
        new Color(0.00f, 1.00f, 1.00f), // 0: 시안 (#00FFFF)
        new Color(1.00f, 0.00f, 1.00f), // 1: 마젠타 (#FF00FF)
        new Color(0.22f, 1.00f, 0.08f), // 2: 라임 (#39FF14)
        new Color(1.00f, 0.53f, 0.00f), // 3: 오렌지 (#FF8800)
        new Color(0.63f, 0.13f, 0.94f), // 4: 퍼플 (#A020F0)
        new Color(1.00f, 1.00f, 1.00f)  // 5: 화이트 (#FFFFFF)
    };

    [Header("아바타 외형 연결 (Inspector에서 드래그 연결)")]
    [Tooltip("정면 방향을 표시하는 발광 바이저의 MeshRenderer")]
    [SerializeField] private Renderer visorRenderer;

    [Tooltip("머리 위 장식 오브젝트 3종 (0: 헤일로, 1: 안테나, 2: 뿔 바이저)")]
    [SerializeField] private GameObject[] accessories;

    [Header("네온 발광 및 로비 프리뷰 설정")]
    [Tooltip("URP Bloom 효과를 이끌어내기 위한 HDR Emission 발광 강도")]
    [SerializeField] private float emissionIntensity = 2.5f;

    [Tooltip("로비 씬의 회전 미리보기 아바타일 때만 체크 (네트워크 동기화 비활성화)")]
    [SerializeField] private bool isLobbyPreview = false;

    [Tooltip("로비 프리뷰 모드일 때 초당 회전 각도")]
    [SerializeField] private float previewRotateSpeed = 35f;

    // 현재 적용된 컬러/장식 인덱스와 실제 색상값 (향후 음파 색상 연동에 사용)
    public int CurrentColorIndex { get; private set; } = 0;
    public int CurrentAccessoryIndex { get; private set; } = 0;
    public Color CurrentNeonColor => GetColorByIndex(CurrentColorIndex);

    /// <summary>
    /// 인덱스를 안전하게 보정하여 네온 색상을 반환하는 유틸리티 함수입니다.
    /// </summary>
    public static Color GetColorByIndex(int index)
    {
        if (NeonPalette == null || NeonPalette.Length == 0)
            return Color.cyan;

        int safeIndex = Mathf.Clamp(index, 0, NeonPalette.Length - 1);
        return NeonPalette[safeIndex];
    }

    private void Start()
    {
        // 1. 로비 3D 미리보기 전용 아바타인 경우: 저장된 로컬 커스텀 정보를 불러와 표시
        if (isLobbyPreview)
        {
            int savedColor = PlayerPrefs.GetInt(PREF_COLOR_KEY, 0);
            int savedAcc = PlayerPrefs.GetInt(PREF_ACC_KEY, 0);
            ApplyAppearance(savedColor, savedAcc);
            return;
        }

        // 2. 인게임 네트워크 아바타인 경우: 이 아바타 소유자(Owner)의 CustomProperties를 읽어 적용
        if (photonView != null && photonView.Owner != null)
        {
            ApplyFromPlayerProperties(photonView.Owner);
        }
    }

    private void Update()
    {
        // 로비 미리보기 아바타라면 Y축 기준으로 천천히 회전시켜 외형을 잘 보이게 연출
        if (isLobbyPreview)
        {
            transform.Rotate(Vector3.up, previewRotateSpeed * Time.deltaTime, Space.World);
        }
    }

    /// <summary>
    /// Photon 플레이어의 CustomProperties에서 컬러/장식 인덱스를 추출해 외형을 갱신합니다.
    /// </summary>
    private void ApplyFromPlayerProperties(Player targetPlayer)
    {
        int colorIdx = 0;
        int accIdx = 0;

        if (targetPlayer.CustomProperties.TryGetValue(PROP_COLOR_INDEX, out object colorObj))
        {
            colorIdx = (int)colorObj;
        }

        if (targetPlayer.CustomProperties.TryGetValue(PROP_ACC_INDEX, out object accObj))
        {
            accIdx = (int)accObj;
        }

        ApplyAppearance(colorIdx, accIdx);
    }

    /// <summary>
    /// [네트워크 콜백] 방 안의 어떤 플레이어라도 CustomProperties가 변경되면 Photon이 자동 호출합니다.
    /// 내 아바타 소유자의 정보가 바뀌었을 때 즉시 외형을 갱신합니다.
    /// </summary>
    public override void OnPlayerPropertiesUpdate(Player targetPlayer, Hashtable changedProps)
    {
        if (isLobbyPreview || photonView == null || photonView.Owner == null)
            return;

        if (targetPlayer != photonView.Owner)
            return;

        if (changedProps.ContainsKey(PROP_COLOR_INDEX) || changedProps.ContainsKey(PROP_ACC_INDEX))
        {
            ApplyFromPlayerProperties(targetPlayer);
        }
    }

    /// <summary>
    /// [네트워크 RPC] 필요 시 외부에서 즉시 모든 클라이언트에게 아바타 외형을 강제 동기화할 때 호출합니다.
    /// </summary>
    [PunRPC]
    public void RPC_ApplyAppearance(int colorIdx, int accIdx)
    {
        ApplyAppearance(colorIdx, accIdx);
    }

    /// <summary>
    /// 실제 바이저 머티리얼의 HDR 발광 색상과 장식 오브젝트의 활성 상태를 변경합니다.
    /// </summary>
    public void ApplyAppearance(int colorIdx, int accIdx)
    {
        CurrentColorIndex = Mathf.Clamp(colorIdx, 0, NeonPalette.Length - 1);
        Color targetColor = GetColorByIndex(CurrentColorIndex);

        // 1. 정면 발광 바이저 색상 및 HDR Emission 적용
        ApplyNeonColorToRenderer(visorRenderer, targetColor);

        // 2. 선택된 장식 1종만 켜고 나머지는 비활성화하며, 장식에도 동일한 네온 발광 적용
        if (accessories != null && accessories.Length > 0)
        {
            CurrentAccessoryIndex = Mathf.Clamp(accIdx, 0, accessories.Length - 1);

            for (int i = 0; i < accessories.Length; i++)
            {
                if (accessories[i] == null) continue;

                bool isSelected = (i == CurrentAccessoryIndex);
                accessories[i].SetActive(isSelected);

                // 비활성 상태인 자식까지 포함해 모든 렌더러에 네온 색상 반영
                Renderer[] accRenderers = accessories[i].GetComponentsInChildren<Renderer>(true);
                foreach (Renderer r in accRenderers)
                {
                    ApplyNeonColorToRenderer(r, targetColor);
                }
            }
        }
    }

    /// <summary>
    /// URP Lit 셰이더 기준 BaseColor와 HDR EmissionColor를 설정해 Bloom 네온 효과를 줍니다.
    /// </summary>
    private void ApplyNeonColorToRenderer(Renderer targetRenderer, Color neonColor)
    {
        if (targetRenderer == null) return;

        // renderer.material에 접근하면 이 오브젝트 전용 복제 머티리얼이 생성되어 다른 플레이어 색상을 덮어쓰지 않습니다.
        Material mat = targetRenderer.material;
        mat.SetColor("_BaseColor", neonColor);
        mat.EnableKeyword("_EMISSION");
        mat.SetColor("_EmissionColor", neonColor * emissionIntensity);
    }
}