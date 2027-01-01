# 布娃娃：让人物瘫倒，再站起来

人物被打倒、摔下楼梯时，动画不知道地面长什么样。布娃娃把关节交给物理：每段肢体是一个胶囊体，彼此用有角度限制的关节相连。

先在“文件 ▸ 项目设置”里启用“布娃娃”。它需要动画和物理，会一起打开。

**1. 在编辑器里生成。** 选中带动画播放器的实体，在动画播放器卡片的菜单里选“生成布娃娃”。编辑器按关节的名字找到肢体，认识 hips、spine、head、upperarm、forearm、thigh、shin 这些常见写法。它给播放器加上 `icicle.Ragdoll`，给每段肢体加上 `icicle.RagdollPart`，撤销一次就能还原。

选中人物，视口会画出胶囊体（琥珀色）和转动范围（蓝色）。不合身的，在检查器里改半径、起点、终点和角度。

**2. 用代码放倒它。** `Velocity` 是人物原来的速度加上这一击，单位米每秒，只生效一次：

<!-- code: Examples/FeatureGallery/Src/Halls/Ragdoll.cs#fall -->

```csharp
ragdoll.Value = ragdoll.Value with { Limp = true, Velocity = push };
```

瘫倒期间，上方的 `CharacterController` 不参与物理，也不挡路。

**3. 等它躺稳，再让它起来。** 先把角色移到人物躺着的地方，再关掉 `Limp`。`RagdollPose.Root` 给出胯部下方的地面、起身时的朝向，以及是不是仰面躺着：

<!-- code: Examples/FeatureGallery/Src/Halls/Ragdoll.cs#get up -->

```csharp
var lies = RagdollPose.Root(world, faller.Figure);
var turned = SimMath.AxisAngle(Vector3.UnitY, lies.Yaw);
// Both clips end above the feet, which is not where the hips lie.
var stands = lies.Position + Vector3.Transform(new Vector3(0f, 0f, lies.FaceUp ? -0.36f : 0.24f), turned);
var ground = physics.Value.Raycast(stands + Vector3.UnitY, -Vector3.UnitY, 3f, new PhysicsQueryFilter(Ground))?.Point ?? stands;
at.Value = at.Value with { Translation = ground + new Vector3(0f, Middle, 0f), Rotation = turned };
ragdoll.Value = ragdoll.Value with { Limp = false };
graph.Value = graph.Value.WithParam(lies.FaceUp ? OnBackParam : OnBellyParam, 1f);
```

人物会在 `BlendOut` 秒内从躺姿过渡到动画。准备两段起身动画，一段从仰卧开始，一段从俯卧开始，按 `FaceUp` 选用。

`Middle` 是角色中心离地的高度，`-0.36f` 和 `0.24f` 是这两段起身动画结束时脚离胯部有多远，都随你的人物而定。

要点：

- 只有一个部位不挂在别的部位上，通常是胯部。人物在三个轴上的缩放必须相同。不满足时会报错并说明原因。
- “躺稳了”由游戏判断，例如所有部位的 `icicle.Velocity` 都低于 0.1 米每秒，并保持一秒。
- `Friction` 越大，关节越硬。轻的人物如果有肢体悬在空中，把它调小。
- 射线会打到躺着的部位。找地面时，用 `Layers` 把部位和地面分到不同的组。
- 瘫软的部位和动态刚体一样受力：重力、物理体积里的重力、风、阻力和浮力，以及水。物理体积按每个胶囊体的中心判断部位在不在里面，用布娃娃的 `Layers` 和它的 `filterMask` 比较。要单独推一个部位，把 `icicle.ExternalImpulse` 或 `icicle.ExternalForce` 写在它的关节上。
- 抓住或吊起一个部位，用 `icicle.PhysicsJoint` 指向它的关节。锚点和轴都写在那个关节自己的空间里：前臂的 `To` 是手腕，锚点写 `To` 就抓在手腕上。
- 用关节连在一起的刚体互不碰撞，任何 `icicle.PhysicsJoint` 都是这样。需要碰撞的，在 `flags` 里勾上刚体互碰（`BodiesCollide`）。
- 只有启用了布娃娃的游戏才会带上它。

例子：`Examples/FeatureGallery` 的布娃娃展厅。按空格把人推下楼梯，它躺稳后自己爬起来，走回原处。
