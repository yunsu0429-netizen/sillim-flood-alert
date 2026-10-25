# SillimFlood — Revit 2027 애드인 (웹 ↔ Revit 동기화)

관리자가 Revit 리본 버튼으로 웹(판정 엔진)과 같은 건물·공간망 속성을 주고받는다. 자세한 설계: `docs/references.md` §12.6

## 설치 (Revit을 끈 상태에서)
```
powershell -ExecutionPolicy Bypass -File revit-addin\deploy.ps1
```
빌드(Revit 2027 API, .NET 10) → `%APPDATA%\Autodesk\Revit\Addins\2027\SillimFlood\` 복사 → `.addin` 작성 →
경로·해시·명령 클래스 포함 여부까지 확인한다. 그다음 Revit을 켜고 리본에 **[침수위험]** 탭이 보이는지부터 확인.

## 사용 순서 (건물 1동, 속성 1개로 왕복부터)
1. 교환 파일 만들기: `.venv\Scripts\python -m src.revit.sync export 419-1 out\revit`
2. Revit **가져오기(웹→Revit)** → `out\revit\<gid>.json` 선택
   - 외곽 벽(네이티브), 공간망 노드(출입구·창문·계단실·세대 = 상자 패밀리)가 'SF 지면'·'SF 반지하 바닥' 레벨에 생김
   - 노드를 선택하면 속성 창 '데이터'에 공유 매개변수(웹_ID, 진입점, 문턱높이, 입구폭, 차수판여부·높이, 체크밸브, 바닥면적…)
   - 실측한 값을 고쳤으면 그 노드의 '가정값'에서 해당 항목을 지운다 (웹 화면의 '가정' 표시가 사라짐)
3. Revit **내보내기(Revit→웹)** → `<gid>.from_revit.json` 저장
4. 웹 반영: `.venv\Scripts\python -m src.revit.sync ingest out\revit\<gid>.from_revit.json`
   (엔진 규칙 검사 후 `data/manual/spaces.json`의 그 건물 항목을 통째로 교체) → 서버 재시작 또는 내보내기

## 문제가 생기면
- 실패하면 전체 예외 내용이 대화상자에 나온다(펼치기). 단계별 로그: `%APPDATA%\SillimFlood\logs\날짜.log`
- 공유 매개변수 파일: `%APPDATA%\SillimFlood\SillimFlood_SharedParams.txt`
- 다시 가져오면 같은 웹_ID의 이전 결과(Comments = WebImport)를 지우고 새로 만든다 (중복 없음)
