# 屏迹 SnipTrace 优化方案（.NET 11 技术路线）

> 文档版本：v1.1
> 更新日期：2026-12-09
> 技术基线：.NET 11 + WPF（net11.0-windows，见 `src/SnipTrace/SnipTrace.csproj`）
> 当前版本：2.0.0
> 关联文档：`docs/DESIGN.md`（设计基线）、`docs/ACCEPTANCE.md`（验收）
> 结论：**继续使用 .NET 11 + WPF，不做 UI 框架迁移**。优化集中在分发体积、启动与内存、视觉系统与界面设计、本地化工程化四条主线。

---

## 实施状态（2.0.0 已落地）

| 项 | 状态 | 落点 |
|---|---|---|
| 八语言键值齐平 | ✅ 已上线 | 补 `语言` / `版本` / `SnipTrace · 正在录制`（ja/ko/fr/es/it）与繁体两条动态文案键；自检新增「八种语言键值齐平」 |
| 缺项回退链 | ✅ 已上线 | `LanguageManager.T` 改为 当前语言 → 英文 → 键名 |
| 覆盖率报告 | ✅ 已新增 | `tools/lang-report.ps1`（`-Detailed` 列键，`-FailOnMissing` 可作门禁） |
| 设计令牌层 | ✅ 已上线 | `Themes/Tokens.xaml`（色阶 / 圆角 / 间距 / 字号 / 动效），`App.xaml` 首位合并 |
| 排版阶梯与焦点环 | ✅ 已上线 | `Type.Display/Title/Subtitle/Body/Secondary/Caption`、`FocusRing`、`KeyCap` |
| 导航 220/88 双档 | ✅ 已上线 | 删除顶部标签栏，`ShellLayout.NavNarrowWidth = 88`，极简档保留图标栏 + 悬浮提示 |
| 首页动作优先 | ✅ 已上线 | 主卡跨两行占 1.7 份宽，GIF/录屏次级卡堆叠，快捷入口收进标题右侧，空态键帽引导 |
| 打包瘦身 | ✅ 已上线 | 删除 `System.Windows.Forms.Design.dll`、框架卫星裁到 7 种、zip 用 `SmallestSize`、可选产出 `.7z` |
| 分层窗口清理 | ✅ 已上线（2.0.1） | `ToastWindow` / `RecordSetupBar` / `RecordingResultWindow` 去掉 `AllowsTransparency`，圆角改由 `WindowFrame.ApplyRounded` 的 `SetWindowRgn` 裁剪（半径按 DPI 换算，造型与原来完全一致）；新增 `ChromeOpaqueBrush`；自检新增「浮窗圆角区域」断言 |
| 剥离 WinForms | ⏳ 排期 2.1 | 托盘换 `Shell_NotifyIcon`、字体/颜色对话框自绘，可再省 ≈19 MB |
| 编解码插件化 | ⏳ 排期 2.1 | `codecs/` + `IImageCodecProvider`，内置 provider 走 WIC |
| 文本缩放 / 高对比度 | ⏳ 排期 2.1 | 需引入 `UISettings.TextScaleFactor`（WinRT），与 TFM 调整一起做 |
| 代码签名 | ⏳ 待证书 | 无证书无法落地 |

---

## 0. 结论摘要

| 判断 | 依据 |
|---|---|
| 不换 Qt / WinUI3 | 产品仅面向 Windows 10 22H2+ / 11，Qt 的跨平台价值为 0；WPF 的透明覆盖层、`RenderTargetBitmap` 导出、Win32 互操作（`BitBlt`、Media Foundation、全局热键）已构成产品核心，重写无收益 |
| 主要成本在「分发」不在「框架」 | 自包含包 178 MB / 482 文件，其中 WinForms 19.3 MB、框架语言卫星 17.1 MB、剩余多为 WPF/CoreLib 固有体积 |
| UI 不需要重做，需要「成体系」 | 现有 32 个 XAML / 4 828 行已有统一画刷与控件样式，但缺少设计令牌层、字号阶梯、焦点与动效规范、导航折叠形态 |
| 语言工程是最大隐性风险 | 8 套字典实测不齐平（395 / 392 键），且键名即中文原文，改一次措辞会静默作废 7 种译文 |

---

## 1. 现状基线（实测）

### 1.1 分发包

| 指标 | 数值 | 来源 |
|---|---|---|
| 自包含发布 | 482 文件 / 178 MB | `dist/publish/win-x64-selfcontained` |
| 自包含 zip / MSI | 75.6 MB / 62.3 MB | `dist/packages` |
| 框架依赖发布 | 5 文件 / 0.6 MB | `dist/publish/win-x64-fx-dependent` |
| 框架依赖 zip / MSI | 0.30 MB / 0.60 MB | `dist/packages` |
| 应用自身程序集 | `SnipTrace.dll` 508 KB + `SnipTrace.Domain.dll` 71 KB | 同上 |
| 体积 Top 项 | `System.Private.CoreLib` 17.4 MB、`PresentationFramework` 15.2 MB、`System.Windows.Forms` 13.5 MB、`PresentationCore` 7.9 MB、`System.Private.Xml` 7.3 MB、`System.Windows.Forms.Design` 5.8 MB、`coreclr` 4.7 MB、`D3DCompiler_47_cor3` 4.5 MB | 同上 |
| 框架语言卫星 | 13 个 culture 目录 / 17.1 MB（cs, de, es, fr, it, ja, ko, pl, pt-BR, ru, tr, zh-Hans, zh-Hant） | 同上 |

### 1.2 代码规模

| 区域 | 文件 | 行数 |
|---|---|---|
| Domain（不依赖 WPF） | 12 | 1 919 |
| Infrastructure | 20 | 3 395 |
| Presentation（含 XAML 4 828） | 55 | 9 271 |
| Localization（8 套 XAML） | 8 | 3 161 |
| 合计 | 70 C# + 32 XAML | 14 867 + 4 828 |

### 1.3 已知技术债

| 项 | 实测 | 影响 |
|---|---|---|
| 透明分层窗口 | 8 个文件、9 处 `AllowsTransparency="True"` | 该窗口走 `UpdateLayeredWindow` 软件合成，动画易掉帧、ClearType 退化为灰度抗锯齿 |
| WinForms 依赖 | `TrayService`（NotifyIcon）、`SettingsView`（FontDialog）、`ColorPicker`（ColorDialog）、`SelfTest`（ToolStripMenuItem 反射） | 带进 19.3 MB 运行时 DLL |
| 语言键不齐平 | en-US 395 键；ja/ko/fr/es/it 各 392（缺「语言」「版本」「SnipTrace · 正在录制」）；zh-TW 缺 2 个动态文案键 | 回退到中文原文 → 日文界面出现中文 |
| 键名 = 中文原文 | `Lang.zh-CN.xaml` 的 `x:Key` 即文案 | 措辞一改，其余 7 种语言全部失效 |
| 图标多为文本字符 | `✂` `●` `▢` `✕` `—` | 不同系统字体渲染不一致、亚像素对齐差、无法统一 24 px 网格 |
| 无文本缩放支持 | 字号为固定 DIP | Windows「文本缩放 150%」时界面文字不跟随（仅 DPI 跟随） |

---

## 2. 优化目标（可验证）

| 指标 | 现状 | 目标 | 验证方式 |
|---|---|---|---|
| 自包含 zip | 75.6 MB | 68.7 MB（2.0.0 实测，−9%）；≤55 MB 还需 LZMA + 剥离 WinForms | `tools/package.ps1` 输出表 |
| 自包含文件数 | 482 | 379（已达成 ≤400） | 同上 |
| 自包含解压体积 | 178 MB | 164.6 MB | `dist/publish/win-x64-selfcontained` |
| 框架依赖包默认化 | 自包含为主推 | 框架依赖为默认，自包含标「离线版」 | 发布说明 |
| 冷启动到托盘可用 | 未测 | < 1.2 s（框架依赖） | `dotnet-counters` + 手动计时 |
| 常驻内存（空闲） | 未测 | < 120 MB working set | `dotnet-counters monitor` |
| 语言齐平 | 5 种缺 3 键 | 8 种全部 0 缺失，CI 阻断 | 单测 + `tools/lang-report.ps1` |
| 分层窗口 | 9 处 | 必需处 ≤ 5 处，其余改 `WindowChrome` | 代码审查 |
| 编辑器 20 标注交互 | 未测 | 稳定 60 FPS | 内置帧率 HUD（Debug 构建） |

---

## 3. 路线图

| 阶段 | 周期 | 内容 | 交付 |
|---|---|---|---|
| P0 | 2 周 | 分发瘦身、语言修复与 CI、设计令牌层、导航与首页改造 | 1.0.7 |
| P1 | 3 周 | 剥离 WinForms、组件库成型、编解码插件化、无障碍与文本缩放、签名 | 1.1.0 |
| P2 | 视触发条件 | DXGI 抓屏、稳定语言键、单文件分发评估、增量更新 | 1.2+ |

---

## 4. 分发与体积

### 4.1 立刻可做（0.5 天，零风险）

1. `package.ps1` 发布后删除 `System.Windows.Forms.Design.dll`（运行时永不需要）—— 省 5.8 MB。
2. 框架语言卫星白名单：只保留 `ja, ko, fr, es, it, zh-Hans, zh-Hant`，删除 `cs, de, pl, pt-BR, ru, tr` —— 省 ≈ 7.9 MB，并消除「系统对话框德语、主界面英语」的割裂。
3. zip 改用最高压缩率（`CompressionLevel.SmallestSize`，比 `Optimal` 再省 5%~10%）；装了 7-Zip 时额外产出一个 LZMA 的 `.7z`，自包含版通常还能再小 20% 左右。

在 `package.ps1` 中增加：

```powershell
$keep = 'ja','ko','fr','es','it','zh-Hans','zh-Hant'
Get-ChildItem $publishDir -Directory |
    Where-Object { $_.Name -match '^[a-z]{2}(-[A-Za-z]+)?$' -and $_.Name -notin $keep } |
    Remove-Item -Recurse -Force
Remove-Item (Join-Path $publishDir 'System.Windows.Forms.Design.dll') -Force -ErrorAction SilentlyContinue
```

### 4.2 发布矩阵调整（0.5 天）

| 包 | 定位 | 默认 |
|---|---|---|
| `-fx-dependent`（0.3 MB） | 已有 .NET 11 桌面运行时（Win11 预装率高） | ✅ 官网首推 |
| `-selfcontained`（瘦身后 ≈ 55 MB） | 离线 / 受限 / 老旧环境 | 标注「离线版」 |

README 与关于页明确两条下载路径；MSI 增加 `MajorUpgrade`（同 `UpgradeCode` 已在 `installer/SnipTrace.wxs`），保证升级为增量替换而非全量重装。

### 4.3 剥离 WinForms（P1，5 天）

| 用途 | 现状 | 替换方案 |
|---|---|---|
| 托盘 | `NotifyIcon`（`TrayService.cs`） | Win32 `Shell_NotifyIcon` + `WM_*` 消息钩子；可复用 `Infrastructure/Interop/NativeMethods.cs` |
| 托盘菜单 | WinForms `ContextMenuStrip` | WPF `ContextMenu`（已有主题化样式）挂在隐藏窗口或 `Popup`，随托盘消息定位 |
| 字体选择 | `FontDialog` | `ChooseFont`（comdlg32）或自绘字体面板（推荐，可预览中英日韩字形） |
| 颜色选择 | `ColorDialog` | 已有取色器 + 自绘 HSV 面板（`ColorPicker.cs` 保留屏幕取色） |
| 自检反射 | `ToolStripMenuItem` | 改为断言托盘菜单 `ContextMenu` 项 |

完成后从 `SnipTrace.csproj` 移除 `<UseWindowsForms>`：再省 ≈ 13.5 MB，并消除 WinForms 与 WPF 双消息循环的偶发焦点问题。

### 4.4 单文件分发（评估，1 天）

`PublishSingleFile=true` + `EnableCompressionInSingleFile=true` 可把 482 文件收成 1 个 exe（约 60–70 MB），代价是首次启动解压 1–3 s、且无法做文件级差量更新。**建议不作为默认**，仅作为「便携单文件」附加产物，供 U 盘场景。

---

## 5. 启动与内存

| 手段 | 收益 | 代价 | 建议 |
|---|---|---|---|
| `PublishReadyToRun=true` | 冷启动 −30% ~ −50% | 体积 +10~20 MB | 仅自包含离线版启用 |
| 页面延迟加载 | 启动 −80~150 ms、峰值内存 −20 MB | 首次切页 30–60 ms | ✅ 实施 |
| 关闭 Server GC（`ServerGarbageCollection=false`） | 常驻内存 −15~30 MB | 几乎无 | ✅ 实施 |
| 大位图生命周期治理 | 跨屏峰值内存 −100 MB 级 | 需审查 | ✅ 实施 |
| `TieredPGO` 默认开 | 稳态性能 | 无 | 保持 |

**页面延迟加载**：`ShellWindow` 现在构造即建 `HomeView`；改为按导航首次访问时实例化并缓存，`SettingsView`（25 KB 逻辑）与 `AboutView` 不再占用启动路径。

```csharp
private readonly Dictionary<string, FrameworkElement> _pages = new(StringComparer.OrdinalIgnoreCase);

private void ShowPage(string key)
{
    if (!_pages.TryGetValue(key, out FrameworkElement? page))
    {
        page = key switch
        {
            "settings" => new SettingsView(),
            "about"    => new AboutView(),
            "recent"   => new RecentView(),
            _          => new HomeView()
        };
        _pages[key] = page;
    }
    PageHost.Content = page;
}
```

**大位图治理**（截图工具内存的 90% 在这里）：
- 冻结帧、导出图、缩略图三份不要同时驻留；缩略图生成后立即释放全尺寸引用。
- `BitmapSource` 一律 `Freeze()`（跨线程共享的前提，已有部分调用）。
- 跨屏 4K 冻结帧按显示器切片持有，导出时才合成；`RenderTargetBitmap` 用完显式置空。
- 录制帧队列已有界，确认 `RecordingEngine` 的队列长度与 `ArrayPool<byte>` 复用。

**测量方法**（写进验收）：

```
dotnet-counters monitor -n SnipTrace --counters System.Runtime[working-set,gc-heap-size,threadpool-thread-count]
```

---

## 6. UI 设计系统

> 现状：`Themes/Theme.xaml`（30 KB，控件样式）+ `Brushes.Dark/Light.xaml`（语义画刷，切换即换肤）已具备正确的换肤机制。缺的是**令牌层、尺度体系、状态规范与页面结构**。本节不推翻现有机制，只在其上补两层。

### 6.1 三层令牌结构

```
基础色阶（Tokens.Primitives.xaml）  →  语义画刷（Brushes.*.xaml，已存在）  →  组件样式（Theme.xaml，已存在）
```

新增 `Themes/Tokens.xaml`（在 `App.xaml` 里先于画刷合并），把散落的硬编码色收敛成阶：

```xml
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:sys="clr-namespace:System;assembly=System.Runtime">
  <!-- 品牌珊瑚：500 为基准，其余为派生 -->
  <Color x:Key="Color.Accent.300">#FF9A91</Color>
  <Color x:Key="Color.Accent.500">#FF6B5F</Color>
  <Color x:Key="Color.Accent.600">#E85B4F</Color>
  <Color x:Key="Color.Accent.Pressed">#D24C41</Color>
  <!-- 中性阶：深色主题取 900~700，浅色主题取 50~300 -->
  <Color x:Key="Color.Neutral.0">#FFFFFF</Color>
  <Color x:Key="Color.Neutral.50">#F3F5F9</Color>
  <Color x:Key="Color.Neutral.100">#E1E7EF</Color>
  <Color x:Key="Color.Neutral.500">#7A8494</Color>
  <Color x:Key="Color.Neutral.900">#1F2733</Color>
  <!-- 圆角 / 间距 / 动效 -->
  <CornerRadius x:Key="Radius.Sm">6</CornerRadius>
  <CornerRadius x:Key="Radius.Md">8</CornerRadius>
  <CornerRadius x:Key="Radius.Lg">12</CornerRadius>
  <sys:Double x:Key="Space.1">4</sys:Double>   <!-- 4 的倍数：4/8/12/16/24/32 -->
  <Duration x:Key="Motion.Fast">0:0:0.12</Duration>
  <Duration x:Key="Motion.Normal">0:0:0.16</Duration>
  <Duration x:Key="Motion.Slow">0:0:0.20</Duration>
</ResourceDictionary>
```

**兼容策略**：`Brushes.*.xaml` 里保留全部现有键（`BgBrush`、`PanelBrush`、`AccentBrush`…），值改为引用令牌色。32 个 XAML 文件一行不用改，后续新控件直接用令牌。

### 6.2 字号与排版阶梯

现状字号散落为 11/12/13/14/15/16/17/20/26。收敛为 6 级（浅色/深色共用）：

| 令牌 | 字号 | 行高 | 字重 | 用途 |
|---|---|---|---|---|
| `Text.Caption` | 11 | 16 | Regular | 状态栏、快捷键提示、辅助说明 |
| `Text.Body` | 13 | 20 | Regular | 正文、列表、表单值 |
| `Text.BodyStrong` | 13 | 20 | SemiBold | 按钮文字、表格表头 |
| `Text.Subtitle` | 15 | 22 | SemiBold | 区块标题（「最近捕获」） |
| `Text.Title` | 20 | 28 | SemiBold | 页面标题（当前 26 偏大，压缩后首屏更稳） |
| `Text.Display` | 26 | 34 | SemiBold | 仅首页主标题 |

规则：
- 中文行高 ≥ 1.5 倍字号（`LineHeight` 显式设置，避免 CJK 挤压）；西文数字用 `Segoe UI Variable`，中日韩用 `Microsoft YaHei UI`（`AppFont` 已是这个顺序，保持）。
- 一处文案最多用一个强调色；同一区块内字号跳级不超过 2 级。
- 按钮文字动词化：「开始截图」「录制 GIF」「打开文件夹」，不用「确定 / 提交」。

### 6.3 间距、圆角、阴影、焦点环

| 项 | 规范 |
|---|---|
| 间距 | 4 的倍数；页面内边距 24；区块间距 20–24；控件内边距 8/12/16 |
| 圆角 | 小控件 6（键帽、标签）、一般控件 8、卡片/浮层 10–12、胶囊 999 |
| 阴影 | 仅浮层与钉图用：`DropShadowEffect BlurRadius=18 ShadowDepth=2 Opacity=0.18`（深色下改用 1 px 边框 + 更浅底，避免脏灰） |
| 焦点环 | 统一 `FocusVisualStyle`：2 px `AccentBrush` 圆角 6，外扩 2 px；**键盘可见、鼠标点击不出现** |
| 点击目标 | ≥ 40 × 40 DIP（DESIGN 4.2 已定，需覆盖工具条图标按钮） |

```xml
<Style x:Key="FocusRing">
  <Setter Property="Control.Template">
    <Setter.Value>
      <ControlTemplate>
        <Border Margin="-2" CornerRadius="8" BorderThickness="2"
                BorderBrush="{DynamicResource AccentBrush}" SnapsToDevicePixels="True" />
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>
```

### 6.4 导航改造（主窗口）

**现状**：`ShellWindow.xaml:39` 固定 `220` 宽左栏，`NavList` 由代码生成，无收起态；窗口 < 1040 时切到顶部标签栏（`TopNavBar`）。

**问题**：220 宽在 860 最小宽下吃掉 26% 宽度；顶部标签栏与左栏两套实现，状态栏与标题栏重复显示「托盘常驻」。

**改造**：

```
┌──────┬────────────────────────────────┐   ┌──┬──────────────────────────────┐
│ ◆ 屏迹│  SnipTrace        — □ ✕        │   │◆ │  SnipTrace       — □ ✕       │
│      │                                │   │  │                              │
│ ▣ 截图│  捕捉，标注，讲清楚            │   │▣ │  捕捉，标注，讲清楚           │
│ ▤ 录屏│  区域截图、GIF 与高清录屏       │   │▤ │  ...                          │
│ ⏱ 最近│  ┌─────────┐┌───────┐┌──────┐│   │⏱ │                              │
│ ⚙ 设置│  │ 区域截图 ││ GIF   ││ 录屏 ││   │⚙ │  (内容区同左，宽度多 132)      │
│ ⓘ 关于│  └─────────┘└───────┘└──────┘│   │ⓘ │                              │
│      │  最近捕获  ▢ ▢ ▢ ▢            │   │  │                              │
└──────┴────────────────────────────────┘   └──┴──────────────────────────────┘
        展开 220 DIP（≥1040）                    收起 88 DIP（<1040）
```

| 规则 | 实现 |
|---|---|
| 两档宽度 | 220 / 88，`DoubleAnimation` 160 ms `CubicEase`；`<1040` 自动收起，用户手动切换后记忆 24 h |
| 收起态 | 仅图标 + `ToolTip`（右侧弹出，500 ms 延迟）；当前页图标淡珊瑚底 + 左侧 3 px 指示条（与编辑器工具按钮同一套选中态语言） |
| 删除顶部标签栏 | 收起态已足够，移除 `TopNavBar` 分支，减少一套布局代码与一处语言键 |
| 标题栏去重 | 「托盘常驻」只留在状态栏；标题栏改放**更新可用**圆点（`8 px` 琥珀）+ 当前语言缩写（`中/EN`），点击直达设置 |
| 状态栏 | 左：快捷键提示（可点击进设置）｜中：最近保存路径（可点击打开文件夹）｜右：语言 / 主题快捷切换 + 版本号 |

### 6.5 首页信息架构

现状三张并排卡（`UniformGrid Columns=3`）平权，模块入口一致；对工具型产品偏「营销页」。改造为**动作优先**：

1. 主 CTA 区块：左侧 2/3 为「区域截图」大卡（含 `F1` 键帽、最近一张缩略图背景 + 渐变遮罩），右侧 1/3 上下堆叠「GIF 录制」「屏幕录制」两个次级卡。
2. 首屏内必须出现最近 4 条捕获（横向缩略图），空态改为**三步引导**：`按 F1 截图 → 拖动框选 → 复制或标注`，配三条快捷键键帽。
3. 移除「快捷入口」（当前显示器全屏 / 所有显示器全屏）独立行，并入主卡右上角的「更多」下拉，减少一行视觉噪音。

```
┌───────────────────────────────┬───────────────┐
│  区域截图  F1           [缩略图]│ GIF 录制       │
│  开始截图 →                    │ Ctrl+Shift+G  │
├───────────────────────────────┼───────────────┤
│  最近捕获  ▢ ▢ ▢ ▢            │ 屏幕录制       │
│                               │ Ctrl+Shift+R  │
└───────────────────────────────┴───────────────┘
```

响应式：`<1040` 时主卡与两个次级卡改单列，最近记录转入可滚动区（保留 DESIGN 4.2 的断点定义，只调整顺序）。

### 6.6 组件库（P1，与 Theme.xaml 合并演进）

| 组件 | 变体 / 状态 | 关键规范 |
|---|---|---|
| Button | Primary / Secondary / Ghost / Danger / Icon | 高度 32（紧凑）/ 40（标准）；圆角 8；按下 1 px 内缩；禁用 opacity 0.45 且保留 Tooltip |
| IconButton | 24 / 32 两档 | 图标 16 px 中线对齐，悬停 8% 白/黑叠加，不用强调色铺底（沿用工具条现行规则） |
| Card | 静态 / 可点 | 圆角 10、1 px 边框、悬停仅提亮 2%（现有 `CardHoverBrush`） |
| SegmentedControl | 2–4 段 | 录制前控制条的「MP4 / GIF」「标准 / 高清 / 超清」统一用它，替代散落的 ToggleButton |
| Switch | 开 / 关 / 禁用 | 轨道 36×20，滑块 16，120 ms 位移；键盘 `Space` |
| Slider | 连续 / 分档 | 分档（线宽、字号）显示刻度点，拖动时气泡显示当前值 |
| KeyCap | 单键 / 组合 | 圆角 6、下边 2 px 深色描边模拟键帽；`Ctrl+Shift+G` 拆成三个键帽 + `+` |
| EmptyState | 图标 + 标题 + 说明 + 主按钮 | 统一 3 行结构，文案动词化 |
| Toast | 信息 / 成功 / 警告 / 可操作 | 圆角 12、`ChromeBrush` 底、右上角消息入场 160 ms；现有 `ToastWindow` 已支持操作按钮，补齐图标与关闭 |
| Skeleton | 卡片 / 行 | 最近记录首次加载用骨架而非空白 |

### 6.7 选区工具条与编辑器的视觉收口

- **工具条**（`SelectionToolbarWindow`）：分组间距 10 px、组间 1 px 竖线；激活工具加**珊瑚色 2 px 外环**（现在只有底色变化，强光环境下不明显）；`ToolTip` 延迟 350 ms，内容第一行功能名、第二行快捷键；滚轮调整笔刷大小时在按钮上方浮出 `128` 式数值气泡 1.5 s。
- **编辑器左栏**：按「绘制（矩形/椭圆/箭头/画笔/高亮/马赛克）｜内容（文字/序号）｜编辑（选择/橡皮）」分三组，组间 8 px 分隔；按钮右下角显示单键快捷键（`R/E/A/P/H/M/T/N/X`），悬停显示键帽。
- **编辑器右栏**：属性改为可折叠分组（颜色 / 线宽 / 字号 / 箭头 / 序号 / 透明度），组标题吸顶；窄屏（<1000 DIP）折叠成浮层时保持同一分组顺序，避免「浮层里换了个顺序」。
- **钉图**：1 px 珊瑚边框保留，加 1 px 内描边白/黑（依主题）提升深色壁纸下的辨识度；圆角 8 + DWM 阴影；缩放百分比胶囊点击复位（已有）。

### 6.8 动效规范

| 场景 | 时长 / 曲线 |
|---|---|
| 悬停变色、按下反馈 | 90 ms `Linear` |
| 导航展开收起、面板折叠 | 160 ms `CubicEase(EaseOut)` |
| Toast 入场 / 退出 | 160 / 120 ms，位移 8 px + 透明度 |
| 主题切换 | 200 ms 全窗透明度过渡（仅覆盖层，不做逐控件动画） |
| 禁止夸张弹跳 | 不使用 `BackEase` / `ElasticEase` |

统一实现为一个附加属性 `Motion.Storyboard`，并在 `SystemParameters.ClientAreaAnimation == false`（系统「减少动画」）或高对比度模式下**直接跳到终态**。

### 6.9 分层窗口技术债

> **实施结果（2.0.1）：已清理 3 处。** `ToastWindow`、`RecordSetupBar`、`RecordingResultWindow` 去掉 `AllowsTransparency`，
> 圆角改由 `WindowFrame.ApplyRounded(window, radius)` 用 `SetWindowRgn` 裁剪窗口区域达成：
> 半径按「DIP × 显示器缩放」换算成物理像素，与 Border 的 `CornerRadius` 完全一致，
> 不会出现「系统圆角 + 自绘圆角」两条弧叠在一起的接缝；尺寸与 DPI 变化时自动重算。
>
> 取舍：区域裁剪的边缘没有抗锯齿，圆角处存在 1 px 阶梯（半径 10/12 基本不可见，胶囊的 24 略明显），
> 换来的是这三个浮窗脱离 `UpdateLayeredWindow` 软件合成、文字恢复 ClearType、界面走硬件合成。
> 不用 `DWMWA_WINDOW_CORNER_PREFERENCE` 的原因：DWM 只给系统标准圆角（约 8 物理像素），
> 高 DPI 下与 DIP 半径对不上，反而会切掉自绘边框的圆角段。

保留 `AllowsTransparency` 的仅限：放大镜（`SelectionMagnifierWindow`）、选区工具条（`SelectionToolbarWindow`）、悬浮介绍、录入提示（`SelectionHintWindow`）——这些必须逐像素透明（工具条与放大镜要与屏幕像素逐点对齐，不能裁边）。

改造为 `WindowChrome` + `DwmExtendFrameIntoClientArea`（或纯 `WindowStyle=None` + 不透明底 + DWM 阴影）：

| 窗口 | 现状 | 目标 |
|---|---|---|
| `ToastWindow` | 透明 | 不透明圆角 + DWM 阴影（可恢复硬件合成） |
| `RecordingResultWindow` | 透明 | 同上 |
| `RecordSetupBar` | 透明 | 同上（若需圆角用 `DWM_WINDOW_CORNER_PREFERENCE`） |
| `SelectionVariantWindow` / `SelectionRatioWindow` / `SelectionBadgeWindow` | 透明 | 属工具条弹出层，可保留 |

收益：减少软件合成窗口、文字恢复 ClearType、动画帧率稳定。

### 6.10 图标系统

现状混用文本字符（`✂` `●` `▢` `✕`）。改造：

1. 建立 `Assets/Icons.xaml`，全部图标为 24 × 24 视框的 `Path` 几何，`Stroke={DynamicResource TextPrimaryBrush}`、`StrokeThickness=1.5`、`StrokeStartLineCap/EndLineCap=Round`。
2. 已有 `SelectionToolbarIcons` 的几何是最接近规范的一套，抽取为共享资源，工具条与编辑器左栏复用同一几何，避免「同一个工具两种画法」。
3. 标题栏窗口按钮（— □ ✕）改用路径几何 + 命中区 46 × 32。

### 6.11 无障碍与国际化适配（P1，3 天）

| 项 | 做法 |
|---|---|
| 文本缩放 | 读 `Windows.UI.ViewManagement.UISettings.TextScaleFactor`（100–225%），乘以全局 `UiScale`；所有字号经 `{DynamicResource}` 或绑定计算，禁止裸写 13/12 |
| 高对比度 | `SystemParameters.HighContrast` 为真时，画刷字典切换到系统色（`SystemColors.*`），并禁用半透明遮罩 |
| 键盘可达 | 每个可交互控件有 `TabIndex` 与可见焦点环；`Esc` 语义统一为「退出当前层」；`Ctrl+Tab` 切页 |
| 屏幕阅读器 | 图标按钮补 `AutomationProperties.Name`（取语言键），状态栏变化用 `AutomationProperties.LiveSetting=Polite` |
| 长文案 | 德语/法语按钮文本设 `TextTrimming=CharacterEllipsis` + `ToolTip` 全文；不用固定宽度按钮 |
| 行高 | CJK 与西文混排时 `LineStackingStrategy=BlockLineHeight`，行高 = 字号 × 1.55 |
| RTL | 暂不支持，但布局用 `FlowDirection` 可继承，避免写死 `Margin` 左右 |

---

## 7. 本地化工程化

### 7.1 立刻修（0.5 天）

1. 补齐缺失键：`语言`、`版本`、`SnipTrace · 正在录制`（ja/ko/fr/es/it）；`{}{0} 唤起选区 · …`、`{}{0} 截图 · {1} GIF · {2} 录屏`（zh-TW）。
2. 回退链改为 **当前语言 → en-US → key**（现为 `TryFindResource(key) ?? key`，缺项直接露中文）：

```csharp
public static string T(string key)
{
    if (string.IsNullOrEmpty(key)) return key;
    if (Application.Current?.TryFindResource(key) is string value && value.Length > 0) return value;
    return _fallback?.TryFindResource(key) as string ?? key;   // _fallback 固定加载 en-US
}
```

### 7.2 CI 门禁（0.5 天）

新增 `tools/lang-report.ps1`：输出每种语言相对 en-US 的缺失/多余键与覆盖率；在 `tests/SnipTrace.Tests` 加一条断言——8 个文件键集合必须与 en-US 完全一致（允许显式豁免白名单）。

### 7.3 稳定键迁移（P2，4 天）

键名由中文原文改为语义 ID（`Settings.Language`、`Tray.Recording`），中文原文进 `Source` 注释；用 source generator 生成 `L.Settings_Language` 强类型访问，编译期发现引用错误。迁移用一次性脚本做「键 → ID」映射表，`Normalize` 期间新旧键并存，两个版本后删除旧键。

---

## 8. 图像编解码插件化（P1，4 天）

WPF 内置不含 WebP/AVIF，粘贴与另存受限。

```csharp
public interface IImageCodecProvider
{
    string Name { get; }                       // "WebP"
    string[] Extensions { get; }                // [".webp"]
    bool CanDecode(ReadOnlySpan<byte> header);
    BitmapSource Decode(Stream stream);
    void Encode(BitmapSource bitmap, Stream stream, int? quality);
}
```

- 启动扫描 `codecs/*.dll`，`AssemblyLoadContext` 独立加载（可卸载、可单独更新、加载失败不影响主流程）。
- 内置 provider 包装 WIC/WPF 编解码，外部 provider 按 `Extensions` 覆盖或追加。
- 失败时必须回退到 PNG（另存为对话框的默认格式），并给出可操作提示。

---

## 9. 可靠性与发布

| 项 | 做法 |
|---|---|
| 代码签名 | 购买 OV/EV 证书；`package.ps1` 增加 `signtool sign /fd SHA256 /tr <RFC3161> /td SHA256`，对 exe 与 MSI 各签一次（当前双方均未签名，SmartScreen 必然拦截） |
| 更新校验 | `UpdateService` 下载后校验 SHA-256（随 Release 发布 `.sha256`），再拉起 MSI；拒绝 HTTP 重定向到非白名单域 |
| MSI 升级 | `MajorUpgrade` + 同 `UpgradeCode`，保证 1.0.x → 1.1 覆盖安装保留 `%LOCALAPPDATA%\SnipTrace` 设置 |
| 崩溃诊断 | 已有 `error.log`（2 MB 轮转）；增加 WER `LocalDumps` 注册表策略说明（可选，用户手动开启），并提供「导出诊断包」（日志 + 设置 + 显示器拓扑 + 版本） |
| 隐私 | 保持零遥测；诊断包本地生成、用户主动分享 |

---

## 10. 性能（条件触发）

| 项 | 触发条件 | 方案 |
|---|---|---|
| 抓屏升级 | 三屏 4K 冻结 > 600 ms，或需支持 HDR / 独占全屏 | `Windows.Graphics.Capture` + DXGI Desktop Duplication，替换 `DesktopCapture` 的 GDI 路径；编码层不变 |
| 渲染优化 | 编辑器 20 标注 < 60 FPS | 为静态标注层加 `BitmapCache`（缩放/平移时位图平移）；马赛克已按块缓存，保持 |
| 帧率 HUD | 自检与验收 | Debug 构建叠加显示帧时间、GC、工作集；Release 不编译 |

---

## 11. 里程碑与工作量

| 阶段 | 事项 | 人日 | 验收 |
|---|---|---|---|
| P0-1 | 删 Design.dll、卫星裁剪、LZMA、发布矩阵 | 2 | zip ≤ 55 MB，文件 ≤ 400 |
| P0-2 | 语言键补齐、回退链、齐平 CI | 1.5 | 8 语言 0 缺失，单测通过 |
| P0-3 | 设计令牌层 + 字号/间距/焦点规范落地 | 3 | 32 个 XAML 无硬编码色，字号只用 6 级 |
| P0-4 | 导航折叠 + 首页信息架构改造 | 3 | 860/1040/1280 三档布局截图 |
| P0-5 | 分层窗口清理（3 处） | 2 | 文字 ClearType 恢复，动画 ≥ 50 FPS |
| P1-1 | 剥离 WinForms（托盘/字体/颜色） | 5 | 自包含 ≤ 155 MB，托盘菜单 8 语言正常 |
| P1-2 | 组件库成型（Button/Card/Switch/Segmented/KeyCap/Empty/Toast/Skeleton） | 4 | 设置页、录制前控制条改用新组件 |
| P1-3 | 编解码插件化 + WebP | 4 | 粘贴/另存 WebP 成功，插件缺失时回退 PNG |
| P1-4 | 无障碍与文本缩放 | 3 | 文本缩放 200%、高对比度、纯键盘操作走查通过 |
| P1-5 | 代码签名 + 更新校验 + MSI 升级 | 2 | SmartScreen 无警告，升级保设置 |
| P2 | DXGI 抓屏 / 稳定语言键 / 单文件 | 10 | 视触发条件单独立项 |

P0 ≈ 11.5 人日，P1 ≈ 18 人日，合计 ≈ 30 人日（不含 P2）。

---

## 12. 风险与回滚

| 风险 | 影响 | 应对 |
|---|---|---|
| 托盘改 Win32 后消息循环异常 | 托盘图标消失 / 菜单不弹 | 保留 `TrayService` 旧实现的开关，灰度一个版本 |
| 令牌层改造引发大面积视觉回归 | 页面错位 | 先加令牌、后替换值，两批提交；保留 `Brushes.*` 键不变 |
| 导航折叠动画掉帧 | 体验倒退 | 用 `RenderTransform` 而非 `Width` 动画；不可达则退化为瞬切 |
| LZMA 压缩兼容性 | 用户解压失败 | 优先 7z 自解压或 `zip` + LZMA 双产物，README 注明 |
| 稳定键迁移破坏现有译文 | 界面出现键名 | 映射脚本 + 齐平 CI 双保险，两版本并存 |

---

## 13. 与设计基线的关系

本文件是**工程优化方案**，不替代 `docs/DESIGN.md` 的产品设计基线。确认后建议在 DESIGN.md 追加一条变更记录（v0.38）：

> v0.38 | 2026-12-09 | 新增优化方案：分发瘦身（WinForms 剥离 / 卫星裁剪 / LZMA）、设计令牌与字号阶梯、导航收起态与首页动作优先改造、语言齐平 CI 与回退链、编解码插件化；技术路线保持 .NET 11 + WPF

同时同步 `docs/ACCEPTANCE.md` 的性能与界面验收项（体积、启动、内存、文本缩放、导航三档）。
