# 同一无线服务失效端点清理 Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans; delegate Core/filter implementation and independent regression cases, then review the integrated result.

**Goal:** 去掉同一服务中已确认失效的旧端点，同时保护身份不明确、配对及临时网络失败记录。
**Architecture:** WirelessEndpointFilter 独立处理有界探测与快照选择，WirelessDiscoveryService负责接入和严格传输匹配；窗口只显示状态与本次清理数量。
**Tech Stack:** C# / .NET10 / WPF，无新增依赖。
**Spec:** ../specs/2026-10-27-wireless-stale-endpoints-design.md

## Global Constraints
- 精确完整服务名+类型分组；不按名字/IP/型号猜设备；只删同组有存活替代时确认失效的地址。
- 16端点/并发4/整批3秒；单探测700ms，两次失败加100ms间隔；原发现10秒总期限保留。
- TCP只用于可达性，不赋予ADB已连接；不修改共享ADB、配对、连接历史或名称缓存。
- 仅编译C#与本地publish，不执行GUI/ADB/测试程序集、不发布。

## Review Focus
- mDNS别名多个端点不可全部标已连接，检测可达也不可越权标连接。
- 超时/取消/全部失败保留记录；晚到结果不得删除或写入错误名称。
- 同名不同标识/不同类型/配对端口互不影响。
- 探测预算、上限、未知错误与部分结果均有界，未检查的记录不删除。
- 过滤后操作重新确认、清理数量及缓存名称文案准确。

## Task 1: Core 与回归
- [x] 先写独立回归：同服务新旧端口、mDNS别名歧义、唯一/配对隔离、全部失败、预算/取消/上限、次轮恢复及可达不等于已连接。
- [x] WirelessEndpointFilter.cs实现探测与过滤；WirelessDiscoveryService接入，严格匹配；不改配对/ADB连接流程。
- [x] Program.cs注册回归，完整Release编译。

## Task 2: UI 和文档
- [x] WirelessDiscoveryWindow显示待确认和本次移除数量，缓存名称说明更明确。
- [x] README及无线发现说明补充清理规则；独立只读审查、修复重要问题后编译。
- [x] 记录验证范围，生成新本地便携目录并核对清单，不自动启动。

## 验证结果

完整Release编译0警告0错误；12组新增回归仅编译。独立静态复审无阻塞问题。真机清理、网络异常和取消行为仍需手工验证。未运行生成程序、未提交或发布。
