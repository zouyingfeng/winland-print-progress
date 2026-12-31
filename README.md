# 打印进度（WinIsland 插件）

有文档在打印时，灵动岛上会自动出现一条打印进度；打完自动收起，平时不占位置。

- **小岛（收起时）**：打印机图标 + 文档名 + 百分比（如 `报告.docx  42%`）。
- **大岛（鼠标移上去展开）**：打印机名称、`已打印 3 / 10 页`、进度条、任务状态（正在打印 / 正在后台处理 / 已暂停 / 排队中……）和队列里还有几个任务。
- **打印结束**：任务从队列里消失后，弹一条小提示：`打印完成` / `已取消打印` / `打印出错`。
- **设置页**（设置 → 插件管理 → 打印进度）：开关岛上显示、开关结束提示、刷新间隔（0.5 秒 / 1 秒 / 2 秒）、当前状态。

## 目录

| 文件 | 作用 |
| --- | --- |
| `plugin.json` | 插件清单（id = `print-progress`，入口 `PrintProgress.dll`，要求宿主 ≥ 2.4.0） |
| `PrintProgress.csproj` | 工程文件；`dotnet build` 即可编译 |
| `global.json` | 钉住 .NET 10 SDK（和宿主用同一代，避免"本地能跑、装到宿主就报错"） |
| `PrintProgressPlugin.cs` | 插件入口：定时读打印队列 → 更新岛内容 / 结束提示 |
| `PrintSpooler.cs` | 调 Windows 打印后台（winspool.drv）读打印机和任务，不依赖第三方库 |
| `PrintJobView.cs` | 岛上的界面（小岛 / 大岛同一个视图，逐帧做展开动画，适配浅色深色） |
| `MorphProgress.cs` | 逐帧动画的进度小工具（禁用 Storyboard，原因见 PLUGIN.md） |
| `PrintSettingsPage.cs` | 设置页 |
| `pack.ps1` | 把构建产物打成 `dist/print-progress.lwp` |
| `dist/print-progress.lwp` | 打好的插件包，可直接安装 |
| `tests/PrintSpoolerProbe/` | 读队列逻辑的小测试程序（`dotnet run --project tests/PrintSpoolerProbe`） |

## 构建

需要 .NET 10 SDK（10.0.200 或更新的 10.0.x）。

```powershell
cd print-progress
dotnet build -c Release
pwsh -File .\pack.ps1 -Configuration Release   # 生成 dist\print-progress.lwp
```

- 如果本插件目录放在 WinLand 仓库里（和 `WinIsland` 文件夹同级，或放在 `samples\` 下），`dotnet build` 后会自动把插件拷到宿主输出目录的 `plugins\print-progress\`。
- 在别的位置也可以手动指定：`dotnet build -c Release -p:WinIslandPluginsDir="C:\...\WinIsland\plugins"`。

## 安装

**方式一（推荐）**：打开 WinIsland「设置 → 插件管理 → 安装插件包…」，选 `dist\print-progress.lwp`。

**方式二**：把 `.lwp` 放进本机 WinIsland 的程序目录下的 `plugins\` 里（例如 `%LocalAppData%\Programs\WinIsland\plugins\`），重启 WinIsland，启动时会自动安装并删掉这个包。

**开发时**：把 `bin\Release\...\win-x64\` 里的 `plugin.json`、`PrintProgress.dll`、`PrintProgress.deps.json`、`PrintProgress.pri` 拷进 `plugins\print-progress\`，然后在插件管理里点「重新加载」。

## 设置项（保存在 `print-progress.*` 下）

| 键 | 默认 | 说明 |
| --- | --- | --- |
| `enabled` | `true` | 是否监视并在岛上显示；关掉后停止轮询、内容清空 |
| `notify` | `true` | 打印结束时是否弹提示消息 |
| `poll_ms` | `1000` | 轮询间隔（毫秒），限制在 300 ~ 5000 |
| `priority` | `80` | 小岛 / 展开的默认优先级（插件管理里还能再覆盖） |

## 它是怎么判断的

- 每隔 `poll_ms` 用 `EnumPrinters` 列出本机 + 已连接的网络打印机，再用 `EnumJobs` 读每个队列的任务（文档名、已打印页数、总页数、状态位、队列位置）。
- 有多个任务时，优先展示占着打印机的那个（打印中 / 暂停 / 出错 / 未就绪），其次是后台处理中，最后才是排队；同一档按队列位置排序。
- 某个队列这次读失败时，沿用上一次成功读到的任务，避免把"没读到"误当成"打完了"。
- 任务从队列里消失 = 结束：最后状态带"正在删除"算已取消，带"错误"算出错，其它算完成。
- 打印后台服务（Spooler）读不到时，保留当前显示并只记一次日志，不误报完成。
- 页面打开"保留打印的文档"时，已打完的任务会留在队列里；带"已打印 / 完成"位、且不在打印或后台处理的这类任务会被过滤掉，不算进行中。

## 已知限制（都是 Windows 打印机制决定的，不是插件能绕过的）

1. **页数靠驱动上报**。有的打印机驱动只报"总页数"、不更新"已打印页数"，进度条就会一直是 0%，只显示状态文字；少数驱动连总页数也不给，这时百分比位置显示「打印中 / 准备中 / 排队中」等短标签，进度条为空。
2. **"完成"是推断出来的**。Windows 不会在任务结束时单独通知"成功 / 失败"，插件只能在任务从队列里消失时，按最后一次看到的状态来判断。如果任务消失得很快（比如刚点取消就没了，两次轮询之间没抓到「正在取消」），也可能被提示成"打印完成"。
3. 非常快就打完的任务（比如打到虚拟 PDF 打印机后立刻保存完成），可能在两次轮询之间就结束了，岛上不会出现进度，只会弹一条完成提示。
4. 读其它用户提交的打印任务可能需要管理员权限（普通权限通常只能可靠看到自己的任务）。
5. 插件只监视本机和当前用户已连接的打印机 / 队列，不会去发现局域网里没连接的打印机。

## 已做的验证

- `dotnet build -c Release`：0 警告 0 错误（.NET SDK 10.0.200，针对宿主 SDK 2.4.0 编译）。
- `tests/PrintSpoolerProbe`：25 项全部通过——结构体内存布局（`JOB_INFO_1` = 96 字节 @x64）、状态位归类、主任务挑选、进度计算，以及本机真实调用 winspool.drv（枚举到 3 台打印机、单次查询 23 ~ 37ms）。
- **真实 WinIsland 宿主（2.7.0）加载**：插件被发现 → 程序集加载（引用 Core 2.4.0.0）→ 初始化 → 连上打印后台（3 台打印机、0 个任务），`plugin.print-progress.log` 与 `plugin.host.log` 均无报错。
- **真实打印任务路径**：临时暂停「导出为WPS PDF」虚拟打印机后提交一页纯文本，插件识别到任务 #35 并驱动岛上视图（无异常）；取消任务后识别到任务结束并清理界面，随后已恢复打印机、队列为空。（这次是手工取消，任务消失太快没抓到「正在取消」状态，所以日志记成了"打印完成"——即上面限制第 2 条描述的情况。）
- **未验证**：真实实体打印机上"已打印页数 / 总页数"的更新表现、鼠标悬停展开 / 收起的动画效果、浅色主题下的观感——这些依赖真实驱动和肉眼观察，留待实际打印时确认。
