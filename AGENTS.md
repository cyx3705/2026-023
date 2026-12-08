# HistoryVulcan AI 工作合同

本文件适用于整个仓库。**当前源码为 8.0.8，固定冻结基线已退役**（DEC-076；保留公开 API 声明、契约白名单与行为验证）。DEC-071 收口统一模块契约，DEC-074/075 定义 nupkg 容器及安全装载。
6.0.0 收口统一模块契约：模块只见 `IModuleContext` 上的窄接口（`ICommandBus` / `ICommandRegistrar` / `IModuleLog` / 运行环境 / 事件），宿主指令的 Data 是写明的 JSON 形状，Services 与 ServiceHost 没有公开类型。各版本的来龙去脉在[有效决策](b-Office/current/有效决策.md)，这里不再逐版复述。
模块接入面只保留模块注册器、命令总线和开发/发布总线（模块走 `--cli vulcan.dev.start/submit/finish`；宿主禁止走开发管线）。进入项目后先确认现行合同和修改边界，
再按任务读取最小必要上下文。

## 模块开发必须走手册（Janus / Mercury / Diana / Aurora / 其它）

对话根在本仓时，只维护 HistoryVulcan 自己。用户要开发、排查或修改其它编号模块时，走[模块开发手册](b-Office/模块开发手册.md)：开 F 盘工作区。禁止留在本仓按绝对路径改 `HistoryClio\<模块主树>`。流程细节只在手册里，这里只留硬边界。

1. 先读本仓 `b-Office/模块开发手册.md`。只有确实涉及外部指令开发或排查时，才按需列目录（`vulcan.command.list domain=<域>`）或按点名查详情（`diana.docs.read command=<完整指令1,指令2>`；不支持按域全量说明工具与按 `domain=` 全域展开，6.1.0 起没有消费文档）。只有 **Diana MCP 工具未暴露或调用失败**时，才记录原因后降级用 MCP 的 `vulcan.command.list` / `vulcan.command.show`；禁止在启动阶段拉取无关模块说明或打开邻接项目 current/worktree。只读看界面先 `diana.view.windows`，再 `diana.view.capture`。
2. 开发管线只给模块、禁止 MCP：同目录 `HistoryVulcan.Cli.exe --cli vulcan.dev.start|submit|finish`。宿主禁止走这三条。
3. **禁止对话根还在正在 `finish` 的那条 `F:\ai工作区` 工作区时调用 finish。** grok 先迁到该模块 Clio 主树 `main`，等成功回执，再跑手册 A–D。其他 AI 不迁根。finish 会删工作区；未迁走就 finish，这一轮对话作废，不要再迁根补救。
4. grok 按手册四步进出工作区。目录已经没了就不要再迁根。
5. **不许停宿主。** 不要 `vulcan.svc.stop` / `restart`、`vulcan.app.quit`，不要杀 `HistoryVulcan.exe`。模块热重载不关宿主。新模块从模板仓 `0000-002-ModuleReady` 派生（`janus.proj.create base=0000-002-ModuleReady`），不要从别的模块仓复制。

## 图形查看必须先走 Diana

只读观察 Aurora 网页（截图、布局/文字核对、重叠或空白区域检查）时，先调用 `diana.view.windows`，
再调用 `diana.view.capture`，并用图像查看工具实际读取返回的 PNG。必须保留尺寸、
捕获方式和 SHA；只拿到文件路径不算完成视觉验证。创建截图时由用户在浏览器选取当前 Aurora 标签页。

**禁止为只读观察调用 Computer Use、点击窗口、移动鼠标或抢占前台。** 只有任务确实需要点击、
输入或拖拽时才使用 GUI 控制。Diana View 工具未暴露或调用失败时，先记录具体原因，不得静默
降级为 GUI 控制；任何会接管鼠标或前台的替代方案都必须先取得用户明确同意。

手册：`b-Office/模块开发手册.md`（6.1.0 起不再发布到 z-Publish）。

> **改动版本线时必须同步本文件**，这与同步 `project.manifest.json` 同等重要。历史冻结记录不约束当前开发线。

## 启动读取顺序

1. 读取根目录 `project.manifest.json`，确认项目身份、当前版本、活动目录和可用命令。
2. 读取根目录 `README.md` 与 `b-Office/current/项目概览.md`。
3. 根据任务读取 `技术合同.md`、`有效决策.md` 或 `验证合同.md`；涉及目录治理时读取
   `b-Office/文档中心.md`，涉及模块接入契约时读取 `b-Office/模块开发手册.md`。
4. 只进入 manifest 声明的活动目录。`z-Publish/`、`bin/`、`obj/`
   和 `artifacts/` 默认不进入源码维护上下文。
5. 不在启动阶段跨项目拉取其他模块说明书；只有接口联调或排障确实需要查具体外部指令时，才按需用 `diana.map.find`、`diana.docs.read command=<完整指令1,指令2>`（最多 8 条）或 `vulcan.command.list` / `vulcan.command.show`（Diana MCP 工具未暴露或调用失败时，记录具体原因后降级到 `vulcan.command.*`）。不要打开邻接项目仓库的
   `b-Office/current` 或 worktree，也不要依赖手写文件表。
6. **其它模块的开发/排查**：停在本条，改走上文「模块开发必须走手册」；不要对本仓「只进入活动目录」
   做例外、去扫邻接 Clio 主树。

## 真值与冲突处理

- 用户当前指令决定任务范围，但不隐式授权提交、推送、正式发布或破坏性操作。
- 现行行为以 `b-Office/current/` 中已接受的合同、三份 `PublicAPI.Shipped.txt`、测试和源码共同判断；讨论方案稿不因放在 current 下就成为现行合同。
- 6.1.0 起没有消费文档（DEC-072）：指令说明书只来自注册自描述。`z-Publish/` 根部是当前候选，
  `z-Publish/history/` 保存不可变发布归档。不得直接编辑生成副本。
- `b-Office/history/` 不是常用读取范围。确需版本背景时读取最小必要文件，历史结论不得覆盖
  current、测试或运行事实。
- 文档与实现冲突时必须指出冲突，不能静默选择一方并改写另一方。

## 版本线与契约边界

- 当前开发线是 **8.x**，源码为 **8.0.8**；不再锁定旧冻结标签或逐版复制 Unshipped 基线（DEC-076）。
  Core 的公开类型就是[模块开发手册](b-Office/模块开发手册.md)「接入契约」的白名单，由 `UnifiedContractCloseoutTests` 守住；宿主内部类可以随意重构。
  新增公开面先推进版本并同步白名单；删除、改签或改载荷语义走主版本并更新消费摘要。宿主源码不得出现具体模块名或按模块域前缀的判断。
- **V8.0 已进入实现与隔离验证阶段**。涉及本次升级时先读 [V8.0 宿主升级书](b-Office/current/V8.0-宿主升级书.md)；`V8-DES-*` 与 REQ-HOST-093…097、DEC-077 对照；原讨论方案以实施决策为准。
  当前源码为 8.0.8；公开 API 保持原窄接口。生产宿主替换与真实模块迁移另行安排，不停止现有宿主。
- MCP/Web 网关归 HistoryPortunus，宿主不得恢复网关实现。模块运行发现仅固定运行区完整包，不扫描项目库或裸 DLL。
- 通用配置保留原存储与已有键；runtime CLI 接受模块 list/ready/reload/install 与显式登记的 node 管理命令，保留当前用户管道、握手及动作批准。
- CI 只执行还原、构建、测试、格式和公开 API 门禁，不执行发布脚本、打标签或部署。
- **门禁只验证本仓库自身**：解决方案与 CI 不得出现指向邻接项目的跨仓库
  `ProjectReference`。依赖其他项目实现的联调用例归各自仓库（DEC-023、DEC-040）。
  各 `YYYY-NNN-*` 目录是独立 git 仓库；本地磁盘上存在不代表属于本仓，也不代表 CI 上存在。

## 工作边界

- 修改前后检查 Git 状态，保留用户已有改动，不回退无关文件。
- 不直接编辑 `z-Publish/` 候选/正式归档或第三方依赖。
- 不把密钥、令牌、个人路径或机器专用状态写入仓库。
- 未经用户明确授权，不执行 Git commit、tag、push、正式发布或删除。
- 新增活动目录、外部依赖或验证命令时，同步更新 manifest 和现行文档。

## 实施与验证

- 优先沿用现有项目结构；开发管线在宿主进程内实现，不以 PowerShell 脚本作为发布引擎。每项现行要求应有可识别编号和对应验收方式。
- 先运行直接相关的快速检查，再按风险运行完整验证。
- 无法执行、未执行和失败必须明确记录，不能写成已通过。
- 完成时，源码、现行文档、manifest、测试与发布边界应相互一致。
