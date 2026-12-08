# Windows x64 실행 파일

[PokerAssistant-win-x64.zip 다운로드](https://github.com/foodybug/poker_assistance/raw/refs/heads/main/releases/PokerAssistant-win-x64.zip)

ZIP 전체를 한 폴더에 압축 해제하고 `PokerAssistant.exe`를 실행하세요. DLL과 `Assets` 폴더를 실행 파일과 함께 두어야 합니다. Windows x64용 Release 빌드이며 .NET 런타임이 포함되어 있습니다.

OCR에 필요한 Visual C++ x64 런타임이 없는 PC에서는 [Microsoft 공식 재배포 패키지](https://aka.ms/vc14/vc_redist.x64.exe)를 설치하세요. 게임 창·카드·액션 버튼 영역을 보정한 뒤 사용합니다. 앱을 여는 것만으로 자동 클릭을 시작하지 않습니다.

- ZIP SHA-256은 [SHA256SUMS.txt](SHA256SUMS.txt)에 있습니다.
- ZIP 내부 `build-manifest.json`은 각 배포 파일의 크기와 SHA-256을 기록합니다.
- 개인 플레이 기록과 학습된 개인 모델은 포함하지 않습니다.
- 개인 데이터의 기본 저장 위치는 `%LOCALAPPDATA%/PokerAssistant/Agent`입니다.
- `scripts/Publish-Windows.ps1`로 재빌드·패키징할 수 있습니다.
- 패키지는 카드 모델·영어/한국어 OCR 데이터·네이티브 의존성·라이선스 고지를 포함합니다.
