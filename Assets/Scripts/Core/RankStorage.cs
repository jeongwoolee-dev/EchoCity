using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using UnityEngine;
using TMPro;
using Photon.Pun;

/// <summary>
/// JSON 직렬화(JsonUtility)를 위해 정의한 플레이어 1인의 누적 전적 레코드입니다.
/// </summary>
[Serializable]
public class PlayerRankEntry
{
    public string nickname;     // 플레이어 닉네임 (고유 식별 키)
    public int totalWins;       // 누적 우승 횟수
    public int bestCubes;       // 단일 경기 최다 큐브 반납 기록
    public int totalCubes;      // 누적 총 반납 큐브 수
    public int totalSteals;     // 누적 대시 강탈 횟수
    public int matchesPlayed;   // 총 참여 경기 수
}

/// <summary>
/// Unity JsonUtility는 최상위 List를 직접 직렬화할 수 없으므로 감싸는 루트 컨테이너 클래스입니다.
/// </summary>
[Serializable]
public class RankDatabase
{
    public List<PlayerRankEntry> entries = new List<PlayerRankEntry>();
}

/// <summary>
/// [역할] 경기 종료(GameManager.OnMatchEnded) 시 참가자들의 전적을
/// 로컬 JSON 파일(Application.persistentDataPath/echo_city_rankings.json) 및 PlayerPrefs에 영구 저장하고,
/// 01_LobbyScene의 3D 네온 전광판(World Space Canvas)에 상위 랭킹을 출력하는 데이터 저장 컴포넌트입니다.
/// 01_LobbyScene(랭킹 보드 표시)과 02_GameScene(경기 종료 자동 기록) 양쪽에서 공용으로 사용합니다.
/// </summary>
public class RankStorage : MonoBehaviour
{
    // === 저장 파일명 및 LobbyManager와 공유하는 PlayerPrefs 키 ===
    private const string JSON_FILE_NAME = "echo_city_rankings.json";
    private const string PREF_RANK_JSON_BACKUP = "EchoCity_RankingsJson";
    private const string PREF_TOTAL_WINS_KEY = "EchoCity_TotalWins";
    private const string PREF_TOTAL_CUBES_KEY = "EchoCity_TotalCubes";

    [Header("로비 3D 랭킹 보드 UI 연결 (01_LobbyScene에서만 연결)")]
    [Tooltip("3D 네온 전광판에 순위표를 출력할 TextMeshPro 텍스트 (02_GameScene에서는 비워 두세요)")]
    [SerializeField] private TMP_Text rankingBoardText;

    [Tooltip("3D 전광판에 표시할 최대 상위 랭커 수")]
    [SerializeField] private int maxDisplayEntries = 5;

    [Header("저장 동작 옵션")]
    [Tooltip("체크 시 02_GameScene에서 경기 종료 이벤트를 자동 구독해 전적을 저장합니다.")]
    [SerializeField] private bool autoSaveOnMatchEnd = true;

    // === 내부 상태 ===
    private bool isSubscribedToGameManager = false;
    private bool hasSavedCurrentMatch = false;

    /// <summary>
    /// JSON 전적 데이터베이스가 저장되는 실제 PC 파일 경로입니다.
    /// </summary>
    public static string JsonFilePath => Path.Combine(Application.persistentDataPath, JSON_FILE_NAME);

    private void Start()
    {
        // 1. 01_LobbyScene처럼 3D 랭킹 보드 텍스트가 연결되어 있으면 저장된 전적을 즉시 출력
        RefreshRankingBoardUI();

        // 2. 02_GameScene에 GameManager가 존재하면 경기 종료 이벤트 구독
        if (autoSaveOnMatchEnd)
        {
            TrySubscribeGameManager();
        }
    }

    private void Update()
    {
        // 02_GameScene에서 실행 순서 차이로 GameManager가 늦게 생성된 경우 안전 구독
        if (autoSaveOnMatchEnd && !isSubscribedToGameManager && GameManager.Instance != null)
        {
            TrySubscribeGameManager();
        }
    }

    /// <summary>
    /// GameManager의 상태 전환 및 경기 종료 이벤트를 1회 구독합니다.
    /// </summary>
    private void TrySubscribeGameManager()
    {
        if (isSubscribedToGameManager || GameManager.Instance == null)
            return;

        GameManager.Instance.OnGameStateChanged += HandleGameStateChanged;
        GameManager.Instance.OnMatchEnded += HandleMatchEnded;
        isSubscribedToGameManager = true;
    }

    private void HandleGameStateChanged(GameState newState)
    {
        // 새 경기가 시작될 때마다 중복 저장 방지 플래그 초기화
        if (newState == GameState.Playing)
        {
            hasSavedCurrentMatch = false;
        }
    }

    /// <summary>
    /// [자동 저장 핵심] 경기가 종료되어 Result 상태로 넘어가면 모든 참가자의 성적을 JSON DB에 반영합니다.
    /// </summary>
    private void HandleMatchEnded(List<PlayerMatchResult> results)
    {
        if (hasSavedCurrentMatch || results == null || results.Count == 0)
            return;

        hasSavedCurrentMatch = true;

        RankDatabase db = LoadDatabase();
        int localActor = PhotonNetwork.InRoom ? PhotonNetwork.LocalPlayer.ActorNumber : -1;

        foreach (PlayerMatchResult matchResult in results)
        {
            if (matchResult == null || string.IsNullOrWhiteSpace(matchResult.Nickname))
                continue;

            string cleanName = matchResult.Nickname.Trim();
            PlayerRankEntry entry = FindOrCreateEntry(db, cleanName);

            entry.matchesPlayed += 1;
            entry.totalCubes += matchResult.Score;
            entry.totalSteals += matchResult.Steals;

            if (matchResult.Score > entry.bestCubes)
            {
                entry.bestCubes = matchResult.Score;
            }

            if (matchResult.IsWinner)
            {
                entry.totalWins += 1;
            }

            // 로컬 플레이어 본인 기록은 LobbyManager 좌측 패널 전적 표시용 PlayerPrefs에도 동기화
            if (matchResult.ActorNumber == localActor)
            {
                int prevWins = PlayerPrefs.GetInt(PREF_TOTAL_WINS_KEY, 0);
                int prevCubes = PlayerPrefs.GetInt(PREF_TOTAL_CUBES_KEY, 0);

                PlayerPrefs.SetInt(PREF_TOTAL_WINS_KEY, prevWins + (matchResult.IsWinner ? 1 : 0));
                PlayerPrefs.SetInt(PREF_TOTAL_CUBES_KEY, prevCubes + matchResult.Score);
            }
        }

        // 누적 승수 -> 최다 큐브 반납 -> 총 반납 수 -> 강탈 수 순으로 정렬 후 저장
        SortEntries(db.entries);
        SaveDatabase(db);

        Debug.Log($"[RankStorage] 경기 전적 저장 완료 (총 {db.entries.Count}명 기록) | 경로: {JsonFilePath}");
    }

    // =========================================================================
    // JSON 파일 & PlayerPrefs 영구 저장 / 불러오기
    // =========================================================================

    /// <summary>
    /// JSON 파일(우선) 또는 PlayerPrefs 백업에서 전적 데이터베이스를 불러옵니다.
    /// </summary>
    public RankDatabase LoadDatabase()
    {
        string json = string.Empty;

        try
        {
            if (File.Exists(JsonFilePath))
            {
                json = File.ReadAllText(JsonFilePath, Encoding.UTF8);
            }
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[RankStorage] JSON 파일 읽기 실패, PlayerPrefs 백업으로 대체합니다: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(json))
        {
            json = PlayerPrefs.GetString(PREF_RANK_JSON_BACKUP, string.Empty);
        }

        if (!string.IsNullOrWhiteSpace(json))
        {
            try
            {
                RankDatabase loaded = JsonUtility.FromJson<RankDatabase>(json);
                if (loaded != null && loaded.entries != null)
                {
                    SortEntries(loaded.entries);
                    return loaded;
                }
            }
            catch (Exception ex)
            {
                Debug.LogWarning($"[RankStorage] JSON 파싱 오류로 새 데이터베이스를 생성합니다: {ex.Message}");
            }
        }

        return new RankDatabase();
    }

    /// <summary>
    /// 정렬된 전적 데이터베이스를 가독성 좋은 JSON 파일과 PlayerPrefs에 동시 저장합니다.
    /// </summary>
    public void SaveDatabase(RankDatabase db)
    {
        if (db == null) return;

        string json = JsonUtility.ToJson(db, true);

        // 1. PlayerPrefs 백업 저장
        PlayerPrefs.SetString(PREF_RANK_JSON_BACKUP, json);
        PlayerPrefs.Save();

        // 2. 실제 JSON 파일 저장 (보고서 DB 증빙 및 영구 보관용)
        try
        {
            string dir = Path.GetDirectoryName(JsonFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            {
                Directory.CreateDirectory(dir);
            }
            File.WriteAllText(JsonFilePath, json, Encoding.UTF8);
        }
        catch (Exception ex)
        {
            Debug.LogWarning($"[RankStorage] JSON 파일 쓰기 실패: {ex.Message}");
        }
    }

    // =========================================================================
    // 01_LobbyScene 3D 네온 전광판 랭킹 보드 출력
    // =========================================================================

    /// <summary>
    /// 저장된 전적 DB를 읽어 로비 3D 랭킹 보드 텍스트를 상위 5명까지 갱신합니다.
    /// </summary>
    public void RefreshRankingBoardUI()
    {
        if (rankingBoardText == null) return;

        RankDatabase db = LoadDatabase();
        StringBuilder sb = new StringBuilder();

        sb.AppendLine("<color=#00FFFF><b>[ ECHO CITY 랭킹 보드 ]</b></color>");
        sb.AppendLine("<size=72%><color=#8FA3BF>순위   닉네임         승수   최다반납   누적반납</color></size>");

        if (db.entries == null || db.entries.Count == 0)
        {
            sb.AppendLine();
            sb.AppendLine("<color=#B0C4DE>아직 기록된 경기 전적이 없습니다.</color>");
            sb.AppendLine("<size=75%><color=#7CE8FF>첫 경기를 완료하면 이곳에 랭킹이 등록됩니다!</color></size>");
        }
        else
        {
            int count = Mathf.Min(maxDisplayEntries, db.entries.Count);
            for (int i = 0; i < count; i++)
            {
                PlayerRankEntry e = db.entries[i];
                string rankColor = (i == 0) ? "#FFD700" : (i == 1 ? "#E0E6F0" : (i == 2 ? "#FF9E64" : "#8FA3BF"));
                string displayName = (e.nickname.Length > 10) ? e.nickname.Substring(0, 10) : e.nickname;

                sb.AppendLine(
                    $"<color={rankColor}><b>{i + 1}위</b></color>   " +
                    $"<b>{displayName}</b>   |   " +
                    $"<color=#66FFCC>{e.totalWins}승</color>   |   " +
                    $"최다 <color=#FFE066>{e.bestCubes}</color>   |   " +
                    $"총 {e.totalCubes}"
                );
            }
        }

        rankingBoardText.text = sb.ToString().TrimEnd();
    }

    /// <summary>
    /// [개발·시연 준비용] Inspector 우클릭 메뉴에서 기존 테스트 전적을 깨끗이 초기화할 수 있습니다.
    /// </summary>
    [ContextMenu("저장된 랭킹 데이터 전체 초기화")]
    public void ClearAllRankings()
    {
        PlayerPrefs.DeleteKey(PREF_RANK_JSON_BACKUP);
        PlayerPrefs.DeleteKey(PREF_TOTAL_WINS_KEY);
        PlayerPrefs.DeleteKey(PREF_TOTAL_CUBES_KEY);
        PlayerPrefs.Save();

        if (File.Exists(JsonFilePath))
        {
            File.Delete(JsonFilePath);
        }

        RefreshRankingBoardUI();
        Debug.Log("[RankStorage] 모든 랭킹 및 누적 전적 데이터가 초기화되었습니다.");
    }

    // =========================================================================
    // 내부 유틸리티 (검색 및 정렬)
    // =========================================================================

    private PlayerRankEntry FindOrCreateEntry(RankDatabase db, string nickname)
    {
        for (int i = 0; i < db.entries.Count; i++)
        {
            if (string.Equals(db.entries[i].nickname, nickname, StringComparison.OrdinalIgnoreCase))
            {
                db.entries[i].nickname = nickname;
                return db.entries[i];
            }
        }

        PlayerRankEntry created = new PlayerRankEntry
        {
            nickname = nickname,
            totalWins = 0,
            bestCubes = 0,
            totalCubes = 0,
            totalSteals = 0,
            matchesPlayed = 0
        };
        db.entries.Add(created);
        return created;
    }

    /// <summary>
    /// 정렬 우선순위: 1) 누적 승수 -> 2) 최다 큐브 반납 기록 -> 3) 총 반납 큐브 -> 4) 대시 강탈 수
    /// </summary>
    private void SortEntries(List<PlayerRankEntry> entries)
    {
        if (entries == null) return;

        entries.Sort((a, b) =>
        {
            int winCmp = b.totalWins.CompareTo(a.totalWins);
            if (winCmp != 0) return winCmp;

            int bestCmp = b.bestCubes.CompareTo(a.bestCubes);
            if (bestCmp != 0) return bestCmp;

            int totalCmp = b.totalCubes.CompareTo(a.totalCubes);
            if (totalCmp != 0) return totalCmp;

            return b.totalSteals.CompareTo(a.totalSteals);
        });
    }

    private void OnDestroy()
    {
        if (GameManager.Instance != null && isSubscribedToGameManager)
        {
            GameManager.Instance.OnGameStateChanged -= HandleGameStateChanged;
            GameManager.Instance.OnMatchEnded -= HandleMatchEnded;
        }
    }
}