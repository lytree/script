#!/usr/bin/env dotnet run
#:package System.CommandLine@*
#:package Spectre.Console@*
#:package Spectre.Console.Ansi@*
#:include Modules/BtsouCli.cs
#:include Modules/BtsouModels.cs
#:include Modules/BtsouPatterns.cs
#:include Modules/BtsouApp.Config.cs
#:include Modules/BtsouApp.Search.cs
#:include Modules/BtsouApp.Output.cs
#:include Modules/BtsouApp.Network.cs
// ============================================================================
// btsou.cs — BTSOU_Plus(PC936 BT 资源聚合搜索)命令行版
//
// 依据本机 BTSOU_Plus_dnSpy 反编译目录的样本代码重写（路径不写入源码）
// 代码重写为单文件 .NET File-Based App,保留原程序核心搜索管线:
//   ResPool.txt 远程配置 -> 关键词编码 -> 搜索 URL 模板 -> HTML/API 解析
//   -> 详情页磁链补全 -> 翻页 -> 过滤(HKW/屏蔽词/智能滤/正则/大小/去重)
//   -> 排序 -> 多格式输出
//
// 与原 GUI 的差异(有意简化):
//   * WebView2 渲染抓取改为纯 HTTP(当前配置内所有库均为 HTTP 直抓模式)
//   * Clash 订阅/Roaming 代理联动不实现,改由 --proxy 直接指定 HTTP 代理
//   * 收藏夹/举报等本地 GUI 交互功能不移植
//
// 用法:
//   dotnet run src/btsou.cs -- list
//   dotnet run src/btsou.cs -- search <关键词> [--lib 名称|--pages N|--sort ...]
//   dotnet run src/btsou.cs -- sync       # 拉取远程搜索源解析后存储本地并记录地址
//   dotnet run src/btsou.cs -- update
//
// 命令解析使用 System.CommandLine 2.x(Option/Argument/Command/SetAction),
// 选项定义见 CmdDefs;--help/--version 由库自动提供。
// 控制台输出使用 Spectre.Console:表格(list/search 结果)、进度条(并发搜索,
// 走 stderr 不污染 stdout 的 JSON/磁链/CSV 机器可读输出)、Markup 高亮。
// 搜索源:联网加载 ResPool.txt/ApiMapping.txt 后自动解析存储为本地快照
//   data/btsou/sources.json(结构化,含来源地址)+ sources.txt(地址清单);
//   离线时优先回退该快照,其次原始 txt 缓存。sync 命令可手动同步。
// ============================================================================

using System.CommandLine;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Spectre.Console;

try { Console.OutputEncoding = Encoding.UTF8; } catch { /* 部分平台不支持 */ }

// ============================ 顶层入口 =====================================
// 命令解析由 System.CommandLine 2.x 完成(见 CmdDefs),退出码经返回值传递
return await CmdDefs.InvokeAsync(args);

// ============================ 类型与实现 ===================================
// (C# 顶层语句程序要求类型声明位于所有顶层语句之后)

// ---------------------------------------------------------------------------
// System.CommandLine 2.x 命令定义(list / search / update,共享全部选项)
// 注:2.0.11 为重构后的新 API — Option<T>(name, params aliases) + Description
// 属性,默认值经 DefaultValueFactory 或手工兜底;入口 root.Parse(args) 后
// ParseResult.InvokeAsync(new InvocationConfiguration(), ct)
// ---------------------------------------------------------------------------
