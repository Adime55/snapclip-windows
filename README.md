<div align="center">

# 轻匣 · SnapClip（Windows 10 / 11 原生版）

**一个软件，直接干掉你托盘里 4 个互相打架的效率工具。**
**截图与标注 OCR · 60fps 硬件录屏与裁切 · 零轮询剪贴板历史 · 一键直填快捷短语**

免费 · 开源 · 纯原生 C# .NET 8 WPF + Win32 · 零广告 · 100% 本地离线

[![Windows](https://img.shields.io/badge/Windows-10%20%2F%2011%20x64-0078D6?logo=windows&logoColor=white)](https://github.com/Adime55/snapclip-windows/releases/latest)
[![.NET 8](https://img.shields.io/badge/.NET-8.0%20WPF-512BD4?logo=dotnet&logoColor=white)](#从源码构建)
[![macOS Edition](https://img.shields.io/badge/macOS%20原生版-5.3MB%20通用包-000000?logo=apple)](https://github.com/Adime55/SnapClip)
[![License](https://img.shields.io/badge/License-MIT-34C759)](./LICENSE)

[**立即下载 Windows 安装包 (.exe)**](https://github.com/Adime55/snapclip-windows/releases/latest) · [**前往 macOS 原生版仓库**](https://github.com/Adime55/SnapClip) · [**反馈建议 / Issues**](https://github.com/Adime55/snapclip-windows/issues)

</div>

---

## 为什么做轻匣？

平时办公写代码、聊微信、做汇报，为了**截图、查剪贴板、填常用短语、顺手录个小屏**，桌面上往往塞了 4 个常驻软件：
- 系统托盘一长排，内存动辄吃掉几百 MB；
- 快捷键天天互相抢、动不动弹广告和会员续费窗；
- 为了用一个高频小功能，被迫忍受几十个永远用不上的冗余按钮。

**轻匣把这四件每天用上百次的高频动作融合成一个极致轻快的原生工具**——舍弃一切花哨累赘，把核心路径打磨到**“一秒行如流水、抬手就收工”**。

---

## 四大核心能力，全是高频精华

### 1. 极速截图 · 标注 · 原地离线 OCR（`Alt + 1`）
- **自动识窗 + 自由框选**：鼠标滑过任意窗口自动吸附高亮，也支持自由拖框微调。
- **单键肌肉记忆标注**：按数字键 `1~7` 秒切工具（`1` 矩形 / `2` 椭圆 / `3` 画笔 / `4` 箭头 / `5` 马赛克 / `6` 文字 / `7` 序号），标完直接按 `C` 或 `Enter` 秒复制收工。
- **原地离线 OCR（`O`）**：基于 `Windows.Media.Ocr` 系统原生引擎，无需联网、不弹外窗，原地提取中英文文字并复制。
- **桌面贴图（`P`）& 一键保存（`S`）**：随时把截图钉在最顶层对照参考。

### 2. 轻便硬件录屏 · 首尾裁切（`Alt + 2`）
- **三种目标秒选**：悬停自动识别窗口、自由框选区域、鼠标在空白处直接按 `Enter` 立刻录制整个屏幕。
- **三档画质 + 系统声音**：支持超清 `60fps` / 高清 `30fps` / 轻量分享 `24fps`，按需一键开关系统声音。
- **防入画红框 & 悬浮条**：录制边界与控制条清晰提示且绝不录进成片。
- **录后自带轻量剪辑台**：拖动左右手柄快速裁切首尾废片，一键 **保存到…** / **复制到剪贴板** / **复制后自动删除**（等你粘贴发给朋友后再静默清掉临时文件，绝不占硬盘）。

### 3. 零轮询剪贴板历史（`Ctrl + 1`）
- 基于 Win32 `AddClipboardFormatListener` 事件驱动零轮询，极低后台占用。
- 完整记录文本、链接、截图、本地文件与微信/QQ/飞书单图文件，**单击直接自动填入当前输入框**。
- 支持收藏置顶、实时搜索、预览 OCR，以及隐私密码管理器进程自动忽略。

### 4. 快捷短语 · 单击直填 · 独立全局热键（双击 `Alt` / `Ctrl + Alt + S`）
- **顶部零弹窗极速快添栏** + **剪贴板一键直存短语**，常用话术、邮箱、指令再也不怕被剪贴板新内容挤掉。
- **单击直接上屏**，支持动态模板变量 `{clipboard}`、`{date}`、`{time}`、`{datetime}`、`{weekday}`。
- **单条短语绑定独立全局快捷键**：连浮窗都不用呼出，在任何输入框按下热键直接秒填。
- **跨平台 JSON 备份互导**：和 [macOS 版轻匣](https://github.com/Adime55/SnapClip) 完美互通短语库。

---

## 快速安装（推荐普通用户）

1. 前往 [**Releases 最新版本**](https://github.com/Adime55/snapclip-windows/releases/latest) 下载 `SnapClip-v1.0.0-Windows-x64-Setup.exe`（已内置完整运行环境，无需单独装 .NET Runtime）。
2. 双击安装，完成后即可从系统托盘与全局快捷键随时呼出。
3. 若 Windows SmartScreen 首次提示“已保护你的电脑”，点击 **更多信息 → 仍要运行** 即可（代码 100% 开源可审计）。

---

## 从源码构建

环境要求：Windows 10/11、`.NET 8 SDK`（打包安装包可选安装 Inno Setup 6）。

```powershell
# 克隆仓库
git clone https://github.com/Adime55/snapclip-windows.git
cd snapclip-windows

# 运行单元测试与不变量回归测试
dotnet test

# 编译运行
dotnet run --project src/SnapClip.App

# 发布便携版 / 构建安装程序
./scripts/build-release.ps1
```

## License

本项目采用 [MIT License](./LICENSE) 开源，欢迎 Star、Fork、提 Issue 与 PR！
