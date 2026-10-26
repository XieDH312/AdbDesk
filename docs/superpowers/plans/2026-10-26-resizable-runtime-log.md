# 可调整运行日志 Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans to implement this approved small plan; delegate the independent preferences/geometry component and review.

**Goal:** 让日志可拖拽、收起并记住用户高度，设备列表获得剩余空间。
**Architecture:** MainWindow 独立 partial 处理 WPF 事件；无 WPF 依赖的 DeviceLogLayout.cs 承担尺寸约束和 JSON 偏好；既有 Core.Tests 通过链接源码编译相关回归。
**Tech Stack:** C# / .NET 10 / WPF，不加依赖。
**Spec:** ../specs/2026-10-26-resizable-runtime-log-design.md

## Global Constraints
- 日志默认150、正常最小100、设备目标最小220 DIP；缩窗不覆盖偏好，收起不停止记录。
- 现有 Windows 应用控制限制仍适用：只编译 C# 测试，不执行测试程序集、GUI、ADB 或手机命令，不更改系统策略。
- 保留6份旧未跟踪计划；仅本地构建，版本仍 beta.12。

## Review Focus
- 切换页签/首帧尚未测量时不保存0高度。
- 最小窗口、连接提示换行和大字体后不挤没设备或覆盖状态栏。
- 收起后无固定205高度残留，展开恢复偏好。
- 取消拖动、窗口临时缩小不覆盖手动高度。
- 损坏/过大JSON、非法数字及保存失败均可恢复，不影响设备操作。

## Task 1: 尺寸约束与持久化
- [x] 在 tests/AdbDesk.Core.Tests/DeviceLogLayoutTests.cs 写有限空间、偏好恢复、JSON损坏/边界、原子保存回归，接入Program与csproj；仅编译。
- [x] 新建 src/AdbDesk.App/DeviceLogLayout.cs：DeviceLogLayoutPreferences(ExpandedHeight=150, IsCollapsed=false) 提供 Load(string path)、Save(string path)、Normalize()；DeviceLogLayout.Calculate(availableHeight, headerHeight, preferredHeight) 返回MinimumLogHeight/MaximumLogHeight/LogHeight/MinimumDeviceHeight。

## Task 2: 界面集成
- [x] MainWindow.xaml 命名设备管理Grid/控制行/设备行/日志行/标题；中间GridSplitter，日志标题加入收起按钮，日志内容命名。
- [x] MainWindow.LogPanel.cs 初始化恢复，在Loaded/可用尺寸变化时约束；拖动结束和键盘上下键保存，折叠标题Auto；MainWindow.xaml.cs构造器接入。
- [x] README追加操作说明；更新验证记录与计划状态，编译完整Release解决方案。

## Task 3: 审查与本地产物
- [x] 独立代码审查布局/偏好/取消/最小尺寸；修复重要问题后复编译。
- [x] 发布到全新的本地dist测试目录，复制说明，核对运行库/工具/文档；不运行、不签名或发布远端。

## 验证结果

2026-10-26：完整 Release 编译通过，0警告0错误。7组新增回归仅编译，未执行；独立静态复审无剩余重要问题。手工交互与高DPI仍待用户验证。发布操作限定本地便携目录，不提交或推送。
