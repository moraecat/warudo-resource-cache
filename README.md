# Warudo Resource List Cache

**한국어** · [English](README.en.md) · [日本語](README.ja.md)

**[최신 버전 다운로드 · ResourceListCachePlugin.cs](https://github.com/moraecat/warudo-resource-cache/releases/latest/download/ResourceListCachePlugin.cs)** · [0.4.1 변경 내역](https://github.com/moraecat/warudo-resource-cache/releases/tag/v0.4.1)

Warudo에서 소스 선택창을 다시 열 때 목록이 늦게 뜨거나 창작마당 썸네일이 비는 문제를 줄이는 Playground 플러그인입니다. 프랍, 환경, 캐릭터, 파티클의 로컬·창작마당 목록에 적용됩니다.

## 설치와 업데이트

**Warudo Pro 0.15.4에서 확인했습니다.** 이 버전의 `ResourceListMemoryCache` 등 내부 API를 사용하므로 다른 버전에서는 컴파일이나 동작에 문제가 생길 수 있습니다.

1. 작업을 저장하고 Warudo를 종료합니다.
2. 위 링크에서 `ResourceListCachePlugin.cs`를 받아 Warudo 설치 폴더의 `Warudo_Data/StreamingAssets/Playground/`에 넣습니다. 업데이트할 때는 기존 파일을 교체하고 한 사본만 남깁니다.
3. Warudo를 시작하고 플러그인 목록에서 **Resource List Cache**를 확인합니다. 로그는 `Player.log`에서 `[ResourceListCache]`로 찾을 수 있습니다.

제거하려면 Warudo를 종료한 뒤 위 스크립트를 빼고 다시 시작합니다. Playground 스크립트는 샌드박스 없이 실행되니 [소스 코드](ResourceListCachePlugin.cs)를 먼저 확인해 주세요.

## 0.4.1에서 달라진 점

- **목록** — Warudo가 파일 변경에 맞춰 갱신하는 메모리 목록을 재사용합니다. 다른 플러그인의 전용 폴더에 들어 있는 프랍은 제외합니다. 목록이 아직 준비되지 않았을 때는 기존 이름 캐시와 3초 캐시를 사용합니다.
- **썸네일** — 지원하는 `.warudo` 파일은 아이콘 메타데이터만 백그라운드에서 읽습니다. 같은 파일의 동시 요청은 하나로 합칩니다. Warudo의 기본 모드 로더가 필요한 경우에는 메인 스레드에서 차례로 처리합니다.
- **창작마당** — 로컬 조회 실패가 창작마당 조회를 막던 문제를 고쳤습니다. 내장 아이콘이 없으면 Steam에서 구독한 항목의 대표 이미지를 받아 저장합니다. 처음 받을 때 인터넷 연결이 필요하며 한 묶음의 프랍은 같은 이미지가 보일 수 있습니다. 아이콘이 없는 로컬 파일은 미리보기가 비어 있을 수 있습니다.

## 캐시 관리

캐시는 `%USERPROFILE%/AppData/LocalLow/HakuyaLabs/Warudo/` 아래에 저장됩니다. 초기화하려면 Warudo를 종료하고 필요한 항목만 지우세요.

- `moraecat_thumbnail_cache/` — 경로, 수정 시각, 파일 크기로 썸네일을 구분합니다. 메모리 한도는 32 MiB이고, 시작할 때 60일간 쓰지 않은 파일과 디스크 캐시의 300 MiB 초과분을 정리합니다.
- `moraecat_resource_name_cache.json` — 목록을 직접 검색해야 할 때 재사용하는 표시 이름입니다.

[개발 기록과 테스트 결과](https://moraecat.me/blog/warudo-source-caching/)

---

[moraecat](https://github.com/moraecat) · MIT
