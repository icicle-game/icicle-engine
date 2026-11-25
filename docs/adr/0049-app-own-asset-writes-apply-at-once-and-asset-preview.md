# 作者资产的编辑：App 自己的写入立即生效、监听回声按内容跳过；拖动中的实时预览只改内存（asset.preview）

App 经自己的 Asset Source 写入、移动或删除文件（`asset.write`、`asset.configure`、`asset.move`、`asset.delete`）后，立即按“文件变了”处理这些路径：对源文件或导入读入文件涉及这些路径的已请求 Asset 发起重新加载，并把路径写入文件变动流。这样不监听文件的 Host（`icicle serve`、Headless run、内存测试）也是写完即在下一次 Step 开头生效。App 为自己写下的每个路径记下内容 hash（删除记作“不存在”）。之后 dev server 的监听再报告这个路径时，App 读一次文件：内容与记录相同就是自己写入的回声，跳过；不同就按外部改动处理。记录只用一次。

作者资产（扩展名被带 `author` 的 Asset Kind 认领的文件）可以用 `asset.preview` 临时换上一份数据，而不写文件。数据由该 Kind 从 JSON 形态解码；它像一次重新加载那样，在下一次 Step 开头按请求顺序生效，Handle 不变，`asset.info` 标为 previewed。之后任何一次重新加载（包括写入该文件引起的那次）都读回文件，预览随之结束。Editor 在一次拖动手势中只发 `asset.preview`，手势结束时才写文件，所以内存与文件的差异只存在于一次手势之内。World Hash 按引用字符串计，不受预览影响。

材质的预览图由 World 之外的缩略图摄影棚画出（`render.thumbnail`），不在 World 里放预览实体。

## Considered Options

- **每次改值都写文件，靠监听 → 重新加载**：拒绝。要经过写盘、去抖、重读、解码，拖动时每帧写盘，还会把工作区刷脏。
- **写完由客户端自己 reload，不跳过回声**：拒绝。不监听的 Host 上要靠调用方记得 reload；监听送回的旧内容会在下一次拖动开始时把预览打回去。
- **按时间窗口丢弃回声**：拒绝。不确定，而且会吞掉窗口内的外部改动。
- **材质改动留在内存，显式保存时才写（脏资产）**：拒绝。会在 Scene 之外再造一种未保存状态，agent 读到的文件与画面长时间不一致。
- **在 World 里放预览实体，或常驻一个预览画布**：拒绝或推迟。前者污染 World 和 Scene；后者要给摄影棚加 Window 绑定，目前每帧一张缩略图已经够用。

## Consequences

- `asset.write`、`asset.configure`、`asset.delete` 的结果带 `reloaded`（排队的重新加载及其 generation），调用方凭它等待生效，不必再自己调 `asset.reload`。
- 写入后多出一次重新加载，断言 generation 编号的测试要随之调整。
- 预览中的 Asset 与文件不一致；`asset.info.previewed` 让 agent 能看出来。
