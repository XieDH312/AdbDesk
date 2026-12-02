# 热点主动发现 Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans with independent DNS codec and UDP discovery components, then integrate and independently review.

**Goal:** 让ADB漏发现时，电脑热点手机也能进入现有发现设备列表。
**Architecture:** MdnsPacketCollector独立解析并关联DNS记录，LanMdnsDiscovery负责按接口有界查询，WirelessDiscoveryService并行合并两个来源后保留已有匹配/清理流程。
**Tech Stack:** C#/.NET10 UDP/WPF，无新增依赖。
**Spec:** ../specs/2026-10-29-hotspot-mdns-design.md

## Global Constraints
- 完整身份与解析边界遵循spec，保留未提交的旧端点清理功能和6份旧计划。
- LAN8地址/2秒/800ms重发/接口64包/总256包/16KiB单包/2048记录；原发现总10秒。
- 不自动连接/配对、不重启ADB、不改变网络设置或后台扫描。
- 仅编译生成程序，不执行受策略限制的C#、GUI、ADB；本地测试目录不发布。

## Review Focus
- DNS压缩循环/坏长度/伪造类型/截断/TTL0不得误发现或越界。
- Android.local跨响应源和接口隔离，PTR/SRV/A分包/乱序可关联。
- 新热点无网关仍查询；VPN/WSL/回环不参与，网卡消失和socket错误不丢已有结果。
- 总预算、取消和迟到回调有界，不保留跨轮结果或泄漏socket。
- ADB失败LAN成功、LAN失败ADB成功，以及清理/名字/操作复核均保持一致。

## Task 1: DNS解析与文本身份
- [x] 新建 MdnsPacketCollector.cs、单独语义测试；修改MdnsServices.Parse保留完整名称，名称缓存允许合法空格标签。
- [x] 压缩指针/边界/TTL/分包关联/跨设备隔离与非法包回归。

## Task 2: 按网卡UDP查询
- [x] 新建LanMdnsDiscovery.cs及注入式测试，网络选择/有界并发/失败保留/取消/迟到callback保护。
- [x] 与已验证查询同样使用临时端口和每网卡组播出口；只查3种ADB服务。

## Task 3: 发现流程集成
- [x] WirelessDiscoveryService内部注入可选LAN委托，public生产启用；ADB/LAN/devices并行合并精确去重与warning，再走原清理和名称流程。
- [x] Program注册新增回归，UI/README/无线发现说明更新，记录实施范围。
- [x] 独立复审重要边界，完整Release编译并生成新本地测试目录；真机和GUI由用户测试。

## 验证结果

完整Release编译0警告0错误，9组新增回归仅编译。独立静态复审无剩余重要问题。已有Python现网诊断证明查询方法可行；新C#组件、GUI和真机仍待用户实测。未提交/发布，保持原版本号。
