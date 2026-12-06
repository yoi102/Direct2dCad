# 安全策略 / Security policy

## 支持的版本 / Supported versions

只为最新发布的版本提供安全修复（见 [Releases](https://github.com/yoi102/Direct2dCad/releases)）。

Security fixes go into the latest release only.

## 报告漏洞 / Reporting a vulnerability

请不要在公开的 Issue 里报告安全问题。请在仓库的 **Security → Report a vulnerability**（GitHub 私密漏洞报告）中提交，写明受影响的版本、复现步骤和影响。收到后会在 GitHub 上回复并在修复发布后公开说明。如果看不到这个入口，请开一个只写"需要私下报告安全问题"、不含任何细节的 Issue，会在那里约定私下联系的方式。

Please do not open a public issue for a security problem. Report it privately through **Security → Report a vulnerability** on this repository, with the affected version, steps to reproduce and the impact. You will get a reply on GitHub, and the fix is disclosed once a release contains it. If that button is not there, open an issue that only says you need to report a security problem privately, with no details, and a private channel will be arranged there.

## 范围 / Scope

尤其关注 / Of particular interest:

- 本机 MCP 服务（`--mcp`、`--mcp-port`、`--mcp-token`）：只监听回环地址，按连接核对客户端进程的 Windows 用户，拒绝浏览器 Origin。绕过这些检查的问题属于安全问题。
  The local MCP server listens on loopback only, checks the Windows user of each client process and refuses browser origins; ways around these checks are in scope.
- 打开 `.d2cad`、DXF、图像或 OLE 内容时的解析问题（崩溃、资源耗尽、越界写入）。
  Parsing of `.d2cad`, DXF, image and OLE content (crashes, resource exhaustion, out-of-bounds writes).
- AI 助手对不可逆操作的审批被绕过。
  Bypassing the AI assistant's approval of irreversible actions.

发布包目前没有代码签名；校验和见每个 Release 的 `SHA256SUMS.txt`，依赖清单见 `Direct2dCad-<版本>.spdx.json`。

Release packages are not code-signed yet; verify them with each release's `SHA256SUMS.txt`. The SBOM is `Direct2dCad-<version>.spdx.json`.
