# 发布清单

## 发布前

1. 工作区干净，`git status` 无 tracked 改动。
2. 全量门通过：

```powershell
pwsh -NoProfile -File tools/verify-all.ps1
```

3. 版本号：`AcFunDanmu/AcFunDanmu.csproj` 的 `<Version>` 与 `CHANGELOG.md` 一致。
4. 打包检查：

```powershell
dotnet pack AcFunDanmu/AcFunDanmu.csproj -c Release -o artifacts/release
```

确认 `lib/netstandard2.1` 与 `lib/net10.0` 都存在，README 与依赖组正确。

## 发布

1. 合并到 `master` 并推送。
2. 在发布提交上打标签并推送：

```powershell
git tag -a 3.0.0 -m "AcFunDanmu 3.0.0"
git push origin master 3.0.0
```

3. 推送 NuGet 包：

```powershell
dotnet nuget push artifacts/release/AcFunDanmu.3.0.0.nupkg --api-key <key> --source https://api.nuget.org/v3/index.json
```

4. 本机库产物取自 CI 的 `native` job（`acfundanmu-native-win-x64`、`acfundanmu-native-linux-x64`），作为 GitHub Release 附件上传。
5. 用 `CHANGELOG.md` 的 3.0.0 段落作为 Release notes。

## 发布后

1. 在 `nuget.org` 确认包页的 README、版本与两个目标框架。
2. 用最小工程分别引用 `netstandard2.1` 与 `net10.0` 验证安装。
3. 只推送发布标签；本地备份标签与临时标签不进入远端。
