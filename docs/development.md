# 빌드 · 테스트 · 실행

```powershell
# 솔루션 빌드
dotnet build Pylon.sln

# 단위 테스트 실행
dotnet test Pylon.sln

# WPF 데스크톱 앱 실행
dotnet run --project src/Pylon
```

플러그인(Node) 순수 함수 테스트는 `node --test tests/Plugins` 입니다 — [플러그인](plugins/README.md)
