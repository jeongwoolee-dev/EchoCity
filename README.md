# 에코 시티 (Echo City)

> **빛과 소리의 3D 실시간 멀티플레이어 음파 시야 보물 쟁탈전**  
> 대학 「메타버스콘텐츠제작실습」 1인 프로젝트 (기획 · 개발 · UI · 사운드 · 테스트)

---

## 1. 프로젝트 개요

| 항목 | 내용 |
| :--- | :--- |
| **프로젝트명** | 에코 시티 (Echo City) |
| **장르 / 시점** | 3D 실시간 멀티플레이어 음파 시야 보물 쟁탈전 / 탑다운 쿼터뷰 |
| **개발 엔진 / 언어** | Unity 6.3 LTS (`6000.3.23f1`) / URP 3D / C# (컴포넌트 기반 아키텍처) |
| **네트워크 엔진** | Photon PUN 2 (한국 리전 `kr` 고정, 2~4인 실시간 동기화) |
| **주요 패키지** | Photon PUN 2, Unity AI Navigation (`NavMeshSurface` / `NavMeshAgent`), TextMeshPro |
| **플레이 규칙** | 제한 시간 3분(180초) 내 어둠 속 아레나에서 **데이터 큐브 5개**를 중앙 포털에 먼저 반납 시 승리 |

---

## 2. 핵심 구현 기능

### ① 완전 암전 & 음파 시야 (Echo Vision & Echo Reveal)
* **완전 암전 환경:** 본 경기(`Playing`) 전환 시 직사광(`Directional Light = 0`), 환경광(`Ambient Light = Black`), Skybox 반사광(`Reflection = 0`), 카메라 배경(`Black`)을 모두 차단합니다.
* **음파 도달 시 일시 노출(Echo Reveal):** 본 경기 중 바닥 데이터 큐브, 바닥 아이템, 상대방 아바타와 머리 위 닉네임은 어둠 속에 숨겨지며, 확산 중인 네온 음파(`EchoWave`) 링이 스쳐 지나가는 순간에만 일시적으로 드러난 뒤 다시 어둠 속으로 사라집니다.
* **5종 음파 트리거:** 발자국(`3m`, 이동 시 `0.6초` 자동), 수동 펄스(`12m`, `Space`/좌클릭), 채팅/감정표현(`15m`, `Enter`/`1~3`), 대시(`6m`, `Shift`/우클릭), 큐브 보유 신호(`5m`, 보유 중 `1.5초` 자동).

### ② 메타버스 소셜 & 아바타 커스터마이징
* **로비 커스터마이징 (`01_LobbyScene`):** 닉네임, 네온 코어 컬러 6종(시안·마젠타·라임·오렌지·퍼플·화이트), 머리 장식 3종(헤일로·안테나·뿔)을 실시간 3D 회전 프리뷰로 설정하고 `Player.CustomProperties`로 모든 참가자에게 동기화합니다.
* **3D 네온 대기 광장 (`WaitingRoom`):** 밝은 조명 아래 자유 이동·채팅·음파 테스트가 가능하며, 방장(`MasterClient`) 전용 `[게임 시작]` 버튼과 공용 `[로비로 나가기]` 버튼을 제공합니다.
* **채팅 연동 심리전:** 채팅 전송 및 감정표현 단축키(`1~3`) 입력 시 좌하단 채팅 로그와 아바타 머리 위 3초 월드 스페이스 말풍선이 출력되며, 동시에 반경 `15m` 초대형 음파가 발동되어 시야 확보와 위치 노출(적·AI 드론 유인) 사이의 심리전을 유도합니다.

### ③ 데이터 큐브 쟁탈 · 대시 강탈 · 중앙 포털 반납
* **MasterClient 단일 승인 원칙:** 동시 획득·강탈 경합을 차단하기 위해 모든 큐브·아이템·점수 판정은 `MasterClient`가 승인한 뒤 `RPC(RpcTarget.All)`로 브로드캐스트합니다.
* **쟁탈 & 반납 루프:** 8개 대칭 포인트에 최대 3개 큐브가 동시 유지되며, 1인 1개 보유 시 머리 위 회전 큐브 표시 및 이동속도 15% 감소(`6.0 → 5.1 m/s`)가 적용됩니다. 중앙 포털(반경 `3.0m`)에서 `1.5초` 유지 시 원형 게이지가 채워지며 `+1점`을 획득하고 3초 후 새 큐브가 재생성됩니다.
* **대시 강탈:** `Shift`/우클릭 대시로 큐브 보유자와 충돌 시 피해자 `1.0초` 스턴과 함께 큐브를 즉시 강탈(공격자도 큐브 보유 중이면 바닥 드롭)합니다.
* **승패 및 3단계 동점자 판정:** 5점 선승 또는 180초 종료 시 `반납 점수 → 종료 시점 큐브 보유 여부 → 대시 강탈 횟수 → 공동 우승` 순으로 자동 정산합니다.

### ④ AI 경비 드론 (Echo Hunter Drone)
* Unity `AI Navigation`(`NavMeshSurface` + `NavMeshAgent`) 기반 4단계 FSM을 `MasterClient` 단일 제어로 운영하며, 기본 1기(3~4인 시 2기 자동 활성)가 배치됩니다.
* **FSM 상태 전환:** `Patrol`(6개 웨이포인트 순찰 `3.5 m/s`) → `Investigate`(반경 `18m` 내 큰 음파 좌표 수색 `5.5 m/s` 후 2초 탐색) → `Chase`(근접 `4.5m` 또는 Raycast 시야 포착 시 4초 추격 `6.2 m/s`) → `Cooldown`(충돌 시 플레이어 `1.5초` 스턴 + 큐브 바닥 드롭 및 `2.0초` 재획득 제한 후 드론 `5.0초` 정지).

### ⑤ 3종 전략 아이템 (`E` 키 발동)
* 맵 외곽 4곳에서 `25초`마다 최대 2개까지 스폰되며 `15초` 미획득 시 자동 소멸합니다.
* **사일런트 부츠:** `6.0초`간 이속 `+20%` 및 발자국 음파 완전 차단.
* **오버차지 소나:** 본인 화면 반경 `25m` 스캔 및 `3.5초`간 큐브·적 위치 발광 마커 표시(AI 경보 유발).
* **EMP 펄스:** 반경 `8m` 내 적 플레이어 `2.0초` 음파 침묵 및 AI 경비 드론 `5.0초` 강제 정지.

### ⑥ 전적 DB 영구 저장 & 하이브리드 오디오
* **전적 DB & 3D 랭킹 보드:** 경기 종료 시 참가자별 승수·최다 반납·누적 반납·강탈 기록을 `Application.persistentDataPath/echo_city_rankings.json`과 `PlayerPrefs`에 영구 저장하고 `01_LobbyScene` 중앙 3D 네온 전광판에 출력합니다.
* **오디오 시스템:** 커스텀 음원(`.mp3`/`.wav`) 슬롯과 C# `AudioClip.Create` 기반 절차적 다크 잔향 신스(미연결 시 자동 대체)를 결합해 3D 공간 효과음과 씬·상태별(로비 / 대기 광장 / 본 경기 / 결과창) 2채널 BGM 크로스페이드를 지원합니다.

---

## 3. 조작 방법

| 키 / 입력 | 기능 |
| :--- | :--- |
| `W` `A` `S` `D` / 방향키 | 아바타 이동 (이동 중 0.6초마다 3m 발자국 음파 자동 발생) |
| `Space` / 마우스 좌클릭 | 수동 펄스 음파 발사 (반경 12m, 쿨타임 2.5초, AI 감지) |
| `Shift` / 마우스 우클릭 | 전방 대시 & 큐브 강탈 (반경 6m 음파, 쿨타임 4.0초, AI 감지) |
| `E` | 보유 중인 전략 아이템 사용 (사일런트 부츠 / 오버차지 소나 / EMP 펄스) |
| `Enter` | 실시간 채팅 입력창 열기 / 전송 (15m 대형 음파 + 3초 말풍선) |
| `1` / `2` / `3` | 감정표현 단축키 (`1`: 도발 / `2`: 도움 / `3`: 인사 + 15m 대형 음파) |

---

## 4. 아키텍처 및 스크립트 구조

단일 책임 원칙에 따라 14개의 컴포넌트 C# 스크립트로 구성되었으며, Unity 6 표준 API(`Rigidbody.linearVelocity`, `FindFirstObjectByType`, `FindObjectsByType`)를 준수합니다.

```text
Assets/Scripts/
├── Network/
│   ├── LobbyManager.cs         # Photon 접속, 커스터마이징 저장, 방 생성·입장, 로비 BGM
│   └── RoomPlayerSpawner.cs    # 4개 모서리 스폰 포인트 배치, 아바타 생성, 카메라 추적 연결
├── Core/
│   ├── GameManager.cs          # 3단계 상태 머신, 180초 타이머, 완전 암전 조명, BGM 크로스페이드, 승패 판정
│   └── RankStorage.cs          # JSON/PlayerPrefs 전적 영구 저장 및 로비 3D 랭킹 보드 갱신
├── Player/
│   ├── PlayerController.cs     # IsMine 이동, 대시, 스턴, 큐브 이속 페널티, 대시 충돌 감지
│   ├── PlayerCustomization.cs  # 6색 네온 컬러·3종 머리 장식 적용 및 CustomProperties 동기화
│   └── PlayerItemHandler.cs    # 외곽 4곳 아이템 스폰·소멸, 획득 승인, E키 3종 효과 발동
├── Echo/
│   ├── EchoEmitter.cs          # 5종 음파 발사·RPC 동기화 및 암흑 속 Echo Reveal 가시성 제어
│   └── EchoWave.cs             # LineRenderer 네온 링 확산, Point Light 페이드, 3D 효과음, AI 소리 통보
├── Gameplay/
│   ├── CubeManager.cs          # 8개 포인트 중 3개 큐브 유지, 머리 위 표시, 대시 강탈·드롭 승인
│   ├── PortalZone.cs           # 중앙 포털 1.5초 반납 트리거 및 월드 스페이스 원형 게이지
│   └── GuardDroneAI.cs         # NavMeshAgent 4단계 FSM(Patrol/Investigate/Chase/Cooldown) 및 EMP 정지
└── UI/
    ├── ChatManager.cs          # RPC 채팅 송수신, 최근 5줄 로그, 아바타 머리 위 3초 말풍선 빌보드
    └── HUDManager.cs           # 상단 타이머, 실시간 스코어보드, 원형 스킬 쿨타임, 대기실·결과창 UI
```

---

## 5. 네트워크 동기화 권한 설계 (Photon PUN 2)

| 동기화 대상 | 동기화 방식 | 권한 주체 |
| :--- | :--- | :---: |
| 아바타 위치 · 회전 | `PhotonTransformView` | 소유자 (`IsMine`) |
| 아바타 컬러 · 장식 · 닉네임 | `Player.CustomProperties` | 소유자 (`IsMine`) |
| 음파 발사 · 채팅 · 말풍선 | `PhotonView.RPC (RpcTarget.All)` | 발동 클라이언트 |
| 경기 상태 · 180초 타이머 · 점수 · 승패 | `Room.CustomProperties` + `RPC` | **`MasterClient`** |
| 큐브 / 아이템 스폰 · 획득 · 강탈 · 반납 | `RPC (MasterClient)` → `RPC (All)` | **`MasterClient`** |
| AI 경비 드론 이동 · FSM 상태 | `PhotonTransformView` + `RPC` | **`MasterClient`** |

---

## 6. 실행 및 2PC 멀티플레이 테스트 방법

1. **Unity 에디터 열기:** Unity Hub에서 `Unity 6.3 LTS (6000.3.23f1)`으로 본 프로젝트를 엽니다.
2. **Photon 서버 설정 확인:** `Assets/Photon/PhotonUnityNetworking/Resources/PhotonServerSettings`에서 `Fixed Region`이 `kr`로 설정되어 있는지 확인합니다.
3. **2PC / 2창 실행:**
   * `File → Build Profiles → Build`로 Windows 실행 파일(`Builds/EchoCity.exe`)을 생성합니다.
   * 두 대의 PC(또는 1대 PC에서 `.exe` 실행 창 + Unity 에디터 `01_LobbyScene` Play)에서 실행 후, 한쪽에서 `[방 만들기]`, 다른 쪽에서 동일한 방 이름으로 `[방 입장]`(또는 `[빠른 참가]`)을 클릭합니다.
   * 대기 광장에서 2인 이상 접속 확인 후 방장 창에서 `[게임 시작]`을 클릭합니다.

---

## 7. 주요 트러블슈팅 기록

1. **비방장 클라이언트 최초 입장 시 대기실 인원(`1/4`) 고정 및 `[게임 시작]` 버튼 노출**
   * **원인:** `AutomaticallySyncScene` 씬 전환 직후 `HUDManager.Start()` 시점에 `PhotonNetwork.InRoom` 동기화가 완료되지 않아 초기 UI 상태가 유지됨.
   * **해결:** 시작 버튼을 기본 비활성화하고 `Update()`에서 `InRoom`·`PlayerCount`·`IsMasterClient` 변화 감지 시 대기실 오버레이와 스코어보드를 즉시 재동기화하도록 보완.
2. **본 경기 암전 전환 시 바닥·벽면 및 큐브·상대방 상시 노출 문제**
   * **원인:** `Directional Light` 밝기만 낮출 경우 `Ambient Light`와 Skybox 반사광으로 지형이 보이고, 발광 머티리얼 및 월드 스페이스 닉네임 UI가 어둠과 무관하게 상시 렌더링됨.
   * **해결:** `GameManager`에서 `Playing` 진입 시 `Directional Light = 0`, `Ambient Light = Black`, `Reflection = 0`으로 완전 암전 처리하고, `EchoWave.ActiveWaves`와 연동한 `EchoEmitter`의 Echo Reveal 시스템으로 음파가 스치는 대상의 `Renderer`/`Canvas`만 일시 활성화하도록 구현.
3. **사운드 이질감 및 씬/상태 전환 시 배경음 끊김 개선**
   * **원인:** 단순 고주파 사인파 단음은 사이버펑크 암흑 분위기와 어울리지 않고, 상태 전환 시 단일 `AudioSource` 교체는 음원이 뚝 끊기는 문제 유발.
   * **해결:** 커스텀 `.mp3`/`.wav` 연결 슬롯과 벽면 잔향(Echo Tail)이 포함된 다크 신스 대체음을 병행하고, `GameManager`에 2채널 `AudioSource` 크로스페이드 시스템을 도입하여 대기 광장·본 경기·결과창 전환을 자연스럽게 연결.