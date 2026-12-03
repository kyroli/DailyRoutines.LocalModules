# DailyRoutines Local Modules

> 个人自用的 DailyRoutines (DR) 本地模块集合，按插件内的原生分类整理。

## 界面 (Interface)

### “跨界传送”大区分组 · [`WorldTravelGroup.cs`](WorldTravelGroup.cs)

在原生“跨界传送”窗口内按陆行鸟、莫古力、猫小胖、豆豆柴四列展示全部服务器，点击直接触发原生确认流程（仅国服）。

<p align="center">
  <img src="images/wtg_icon.png" alt="“跨界传送”大区分组模块信息" width="600" />
</p>
<p align="center">
  <img src="images/wtg_preview.png" alt="“跨界传送”大区分组界面效果" width="600" />
</p>

### 天书连线概率 · [`WondrousTailsPredictor.cs`](WondrousTailsPredictor.cs)

在库洛的奇谈书界面实时计算 1 / 2 / 3 条连线概率并按阈值配色提示，辅助洗牌决策。

<p align="center">
  <img src="images/wt_icon.png" alt="天书连线概率模块信息" width="600" />
</p>
<p align="center">
  <img src="images/wt_preview.png" alt="天书连线概率界面效果" width="600" />
</p>

### 自动雇员作业(改) · [`AutoRetainerWorkCustom.cs`](AutoRetainerWorkCustom.cs)

基于官方 `AutoRetainerWork` 修改，新增：

- **跳过对话联动**：与雇员交互期间自动开关“自动跳过对话”。
- **异常低价保护**：自动改价时跳过跌幅超过阈值的异常最低价。

> [!NOTE]
> 依赖 DR 模块 `AutoTalkSkip`、`AutoRefreshMarketSearchResult`、`BetterMarketBoard`；启用时请关闭官方原版。

<p align="center">
  <img src="images/arwc_icon.png" alt="自动雇员作业(改)模块信息" width="600" />
</p>

## 金碟游乐场 (Gold Saucer)

### 九宫幻卡自动化 · [`AutoTripleTriad.cs`](AutoTripleTriad.cs)

自动与 NPC 连续进行九宫幻卡对战，支持按指定次数或集齐未拥有卡牌后停止、自动选用最高胜率卡组及实时显示掉落状态。

> [!WARNING]
> 仅负责交互控制，须配合并开启外部插件 **TriadBuddy** 使用。

<p align="center">
  <img src="images/att_icon.png" alt="九宫幻卡自动化模块信息" width="600" />
</p>
<p align="center">
  <img src="images/att_preview.png" alt="九宫幻卡自动化面板预览" width="600" />
</p>

### 金碟机遇临门辅助 · [`GoldSaucerGATEsHelper.cs`](GoldSaucerGATEsHelper.cs)

部分功能移植自 Saucy：

- **喷风中的幸存者**：标示安全站位并区分就位状态。
- **必中一闪快刀斩魔**：提前绘制竹子劈砍范围。
- **空军装甲驾驶员**：自动锁定射击正分目标，避开炸弹。

<p align="center">
  <img src="images/gsgh_icon.png" alt="金碟机遇临门辅助模块信息" width="600" />
</p>
<p align="center">
  <img src="images/gsgh_preview_wind.png" alt="喷风中的幸存者安全站位提示" width="326" />
  <img src="images/gsgh_preview_slice.png" alt="必中一闪快刀斩魔范围绘制" width="269" />
</p>

### 自动每周仙人仙彩(改) · [`AutoJumboCactpotCustom.cs`](AutoJumboCactpotCustom.cs)

基于官方 `AutoJumboCactpot` 修改，新增“一号多买”模式（首张随机生成，15 秒内后续购买沿用同一号码）。

> [!NOTE]
> 启用时请关闭官方原版。

<p align="center">
  <img src="images/ajc_icon.png" alt="自动每周仙人仙彩(改)模块信息" width="600" />
</p>

## 常规 (General)

### 自动任务说话 · [`AutoQuestSay.cs`](AutoQuestSay.cs)

点击任务目标时自动解析本地任务文本并在 `/say` 频道发送要求台词，支持中、日、英、德、法客户端。

<p align="center">
  <img src="images/aqs_icon.png" alt="自动任务说话模块信息" width="600" />
</p>
<p align="center">
  <img src="images/aqs_preview.png" alt="自动任务说话聊天框效果" width="600" />
</p>

## 生产与采集 (Craft & Gather)

### 捕鱼人动画跳过 · [`FisherAnimationSkipper.cs`](FisherAnimationSkipper.cs)

跳过抛竿、提竿、收杆等大部分钓鱼动画；切职捕鱼人时自动显示悬浮开关，切出自动关闭并还原。

<p align="center">
  <img src="images/fas_icon.png" alt="捕鱼人动画跳过模块信息" width="600" />
</p>

## 使用方法 (Usage)

1. 按需下载对应的 `.cs` 单文件模块。
2. 在 DailyRoutines 设置 → **本地模块** 中点击 **+ 添加**，填入路径并开启加载。
3. 在对应分类标签页中启用模块。

<p align="center">
  <img src="images/local_modules_list.png" alt="DailyRoutines 本地模块加载设置" width="600" />
</p>
