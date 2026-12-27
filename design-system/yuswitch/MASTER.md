# YuSwitch（禹枢）设计系统 — Nocturne II（层次化修订）

> 2026-12-26 重设计。取代原先「全部同一种灰 + 细线圈」的做法，改为靠 **面 / 字 / 操作** 三个维度建立层次。
> 深色为默认主题，`wwwroot/app.css` 的 `:root` 即深色令牌；`[data-theme="light"]` 只覆盖令牌。**所有颜色必须走 `--eg-*` 变量，禁止在组件里写 hex。**

## 1. 层次模型（本次重设计的核心）

| 层级 | 用在哪里 | 深色 | 浅色 |
|---|---|---|---|
| L0 页面底 | `<main>` 背景 | `--eg-bg` `#141623` | `#eef1f9` |
| L1 卡片面 | 卡片、表格容器、弹窗、抽屉 | `--eg-surface` `#1b1e2e` | `#ffffff` |
| L2 抬升面 | 表头、嵌套面板、悬停行、KPI 强调卡 | `--eg-surface-2` `#222638` | `#f5f6fd` |
| L3 凹陷面 | 输入框、代码块（比所在面 **更深**，表示「可填 / 只读内容」） | `--eg-input` `#151725` | `#f7f8ff` |
| 侧栏 | 导航 | `--eg-side-1` `#171923` | `#ffffff` |

规则：
- 卡片必须能从页面底上「浮」出来：靠明度差 + 1px 柔和边框（`--eg-border`），**不靠阴影**（阴影只在抽屉、弹窗、toast 上用）。
- 输入框在卡片里要 **看起来是凹进去的**：底色用 `--eg-input`，边框用 `--eg-control-border`（过 3:1），并获得焦点时描边变 `--eg-primary`。
- 表格表头 / 标签行用 `--eg-surface-2`，与数据行（`--eg-surface`）区分。

## 2. 文字层级（三级，禁用低于 12px 的正文）

| 令牌 | 用途 | 深色 | 浅色 | 对比度 |
|---|---|---|---|---|
| `--eg-text` | 标题、主数值、表格主字段 | `#f1f1f5` | `#1e2029` | ≥ 13:1 |
| `--eg-text-2` | 表格次要字段、正文说明 | `#b4b8cc` | `#4a4e5c` | ≥ 7.3:1 |
| `--eg-text-3` | 标签、表头、提示 | `#8f94ab` | `#666b7d` | ≥ 4.7:1 |

- 页面大标题 24px / 600；区块标题 15px / 600；卡片标题 13px / 500；表头 11px / 500 / 字距 0.06em（原 10.5px 已提高）。
- **最小字号 12px**（原先 9.5–11.5px 的标签整体上调）。Only 纯装饰性文字（如侧栏品牌副标题）可到 11px。
- KPI 数值 24–28px / 600 / 等宽数字（`font-variant-numeric: tabular-nums`）；次级数值 12.5px。
- 数字列右对齐、等宽（`.eg-num`、`JetBrains Mono`）。

## 3. 操作层级（一屏只有一个主操作）

| 类名 | 外观 | 用途 |
|---|---|---|
| `.btn-primary` | **实心** accent 底 + 深色字（`--eg-on-primary`） | 每屏 **恰好一个**：新建 / 保存 |
| `.btn-secondary` | 透明底 + 1px `--eg-control-border` | 普通操作：刷新、取消、行内「编辑」 |
| `.btn-ghost` | 无边框，悬停才出现底色 | 行内次要操作、工具栏图标按钮旁的文字 |
| `.btn-danger`（实心）/ `.btn-outline-danger` | 红色 | 仅破坏性操作；与主操作 **左右分开** |
| `.eg-segmented` | 一组互斥标签页（「全局价目表 / 服务商模型覆盖」「明细 / 按服务商」） | **不是按钮**：选中的那一项用 `--eg-surface-2` + 高亮文字，不用 accent 填色 |
| `.eg-btn-icon` | 27–30px 方形图标按钮，**必须有 `aria-label`** | 复制、删除、关闭 |

**禁止**：用 `.btn-primary` 渲染标签页或「刷新」；一屏出现两个 `.btn-primary`。

## 4. 颜色令牌（已按 WCAG AA 验算）

语义色在各自淡底（`*-soft`）上需 ≥ 4.5:1。状态不能只靠颜色表达：成功/失败要同时有图标或文字。

- 新增令牌：`--eg-control-border`（输入框/按钮边框，≥ 3:1）、`--eg-on-primary`（实心按钮上的文字）、`--eg-surface-3`（预留给更深的凹槽）。
- `code` 文字用 `--eg-accent-text`（不要用 `--eg-primary`，深色下只有 4.18:1）。

## 5. 组件约定

- **表格 `.eg-gtable`**：表头 38px；行高 ≥ 52px；单元格左右留 16px；行分隔线 `--eg-border-soft`。被截断单元格必须给鼠标 **和** 键盘都能获取全文的方式（`title` + 可聚焦）。
- **空状态 `.eg-empty`**：图标 + 一句话 + （可选）一个次要操作按钮。禁止只显示「—」。
- **弹窗 / 抽屉**：必须 `role="dialog" aria-modal="true" aria-labelledby="<标题 id>"`；打开后焦点移入；Esc 与点击遮罩可关闭；关闭后焦点回到触发按钮。关闭按钮必须有 `aria-label="关闭"`。
- **表单**：每个 `<input>/<select>/<textarea>` 都要有程序化关联的 `<label for>` 或 `aria-label`。校验错误解析 `{errors:{field:msg}}`，挂到对应字段下方（`is-invalid` + `aria-invalid` + `aria-describedby`），聚焦第一个出错字段。必填项标 `*`。
- **徽章 / 药丸**：12px，等宽；语义靠图标+文字，不单靠颜色。
- **toast**：`role="status"` / `aria-live="polite"`；错误用 `role="alert"`。
- **动效**：所有过渡 0.14–0.18s；抽屉滑入 ≤ 0.22s；必须有 `@media (prefers-reduced-motion: reduce)` 关闭动画。
- **断点**：`≤640px` 手机 / `641–1199px` 平板 / `≥1200px` 桌面。手机上内容左右内边距 16px；页头操作区必须可换行。

## 6. 无障碍基线

- `html lang="zh-CN"`；`<main id="main" tabindex="-1">` + 「跳到主内容」链接。
- 所有可点击元素键盘可达，焦点环 2px `--eg-primary`（已有全局 `:focus-visible`，不要覆盖成 `none`）。
- 启停开关用 `<button role="switch" aria-checked="..." aria-label="<对象名> 启用状态">`。
-图表 SVG 提供 `role="img"` + `aria-label` 摘要；文字 ≥ 12px。
