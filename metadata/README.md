# 已发布客户端发现入口

本目录维护面向既有客户端的更新发现与跨代屏障配置：

- `updates/channels.json`：保留历史客户端发现协议。
- `updates/v1/channels.json`：记录 g0180 三资产发现目标，0.x 系列 Host 使用 `prerelease` 通道。
- `updates/v2/channels.json`：保留已发布的 0.17 三资产发现目标。
- `updates/legacy-policy.json`：只追加更新屏障的权威文件；仓库根目录的 `update-policy.json` 为其逐字节投影。

以上公开文件仅服务既有客户端的发现流程，当前 0.18 运行时仍使用各自独立的数据、插件与签名协议。

生成与校验命令：

```text
python -B tooling/legacy_updates.py generate
python -B tooling/legacy_updates.py check --base origin/main
```

0.18 更新屏障与[新目录安装说明](../docs/users/install-018.md)必须先经受保护 PR 合入 `main`，并从官方固定来源回读核验通过后，才允许公开发布 0.18 资产。本地检查通过并不授予候选构建、tag 或正式发布资格。
