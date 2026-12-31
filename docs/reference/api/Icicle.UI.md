# Icicle.UI

The types of `Icicle.UI` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [AlignItems](#alignitems): Where the children of a node go across the direction in which they follow each other: up and down in a row, left and right in a column.
- [DimensionValue](#dimensionvalue): A width, height or place: pixels, a share of the parent, or as large as the content; a plain number means pixels.
- [Edges](#edges): Four-side spacing: top, right, bottom, left.
- [FlexDirection](#flexdirection): How the children of a node follow each other.
- [Gap](#gap): Spacing between rows and columns in a flex container.
- [IUiBuildContext](#iuibuildcontext): Build context supplying `IUiBuildContext.Memo` build boundaries and persistent `IUiBuildContext.State`.
- [IconName](#iconname): All 135 bundled UI icons in the exact glyph order of the icon font.
- [JustifyContent](#justifycontent): Where the children of a node go along the direction in which they follow each other, when there is room left.
- [OverflowMode](#overflowmode): `OverflowMode.Scroll` clips like `OverflowMode.Clip` and scrolls along `LayoutStyle.ScrollAxis`.
- [PositionMode](#positionmode): Whether a node stands in line with its siblings.
- [Radii](#radii): Corner radii: top-left, top-right, bottom-right, bottom-left.
- [UiBorder](#uiborder): Inside border widths and color.
- [UiColor](#uicolor): sRGB RGBA color with straight-alpha components in `[0, 1]`.
- [UiColorStop](#uicolorstop): Gradient color stop with `UiColorStop.Offset` in `[0, 1]`.
- [UiFill](#uifill): A solid `UiColor` or `UiGradient` fill.
- [UiGradient](#uigradient): Gradient fill interpolated in Oklab unless `UiGradient.Space` is `UiGradientSpace.Srgb`.
- [UiIcons](#uiicons): Icon code-point and tone-color lookup helpers.
- [UiImage](#uiimage): Image painted inside a node's box over its background.
- [UiImageFit](#uiimagefit): How a picture fills a node of another shape.
- [UiImageSampling](#uiimagesampling): How a picture looks when it is not drawn at its own size.
- [UiImageSource](#uiimagesource): What an image node shows: an explicit texture, a Window Texture, or uploaded RGBA pixels.
- [UiNode](#uinode): A piece of the UI: a box with text, a picture or other nodes in it.
- [UiOutline](#uioutline): Outer focus/highlight ring drawn `UiOutline.Offset` outside a node's box.
- [UiPaintStyle](#uipaintstyle): Paint-only visual style properties; state variants may only change these so they never relayout.
- [UiPlugin](#uiplugin): Registers the GPU UI system: `icicle.ui` Render Path, `icicle.ui.render` Render Feature, `UiRuntime` resource, `icicle.ui.input` consumption system, and `ui.*` RPCs.
- [UiPointerEvents](#uipointerevents): Whether a node can be under the pointer.
- [UiRole](#uirole): Semantic control roles; 11 are focusable by default.
- [UiRuntime](#uiruntime): Runtime registry connecting UI Surfaces to window HUD cameras, offscreen image cameras, and Host Input: routes each window's events to its HUD and 3D world panels, resolves cursor and IME ownership across surfaces, and projects world-panel IME rectangles into window coordinates.
- [UiShadow](#uishadow): Drop or inset box-shadow layer.
- [UiStyle](#uistyle): Combined layout, paint, and cursor style for a `UiNode`.
- [UiSurface](#uisurface): Complete UI input state machine paired with a `UiTree`: rounded-box picking, bubbling, pointer capture/lock, multi-click detection, hover intents with submenu safe triangles, Panel focus scopes, 7 composite roving widgets with type-ahead, strict keyboard routing, clipboard, drag-and-drop with edge auto-scrolling and OS file drops, and timed tooltips.
- [UiText](#uitext): Text attached to a UI node: plain string or rich spans, style, and wrapping/truncation options.
- [UiTextInput](#uitextinput): Editable text field configuration; in-flight typed text lives in `UiTree.State`.
- [UiTree](#uitree): Declarative UI tree supporting memoized `BuildBoundary` subtrees, stale-boundary verification, 5-layer Portals, virtualized lists and grids, smooth scrolling, and incremental GPU instance emission.
- [UiVariants](#uivariants): Paint-only overrides applied in order: Hover → Press → DropTarget → FocusVisible.
- [UiVectorStroke](#uivectorstroke): Anti-aliased GPU polyline or quadratic Bezier stroke in node-local logical coordinates.
- [WorldUiSurfaceOptions](#worlduisurfaceoptions): Registration descriptor for an interactive 3D world-space UI quad panel.

## AlignItems

`enum AlignItems`

Where the children of a node go across the direction in which they follow each other: up and down in a row, left and right in a column.

Used in: Benchmark, FeatureGallery, LakeLights, StarCatch.

- `Start`: At the top or left.
- `Center`: In the middle.
- `End`: At the bottom or right.
- `Stretch`: They fill the node when they have no size of their own, which is the default.

## DimensionValue

`record struct DimensionValue : IEquatable<DimensionValue>`

A width, height or place: pixels, a share of the parent, or as large as the content; a plain number means pixels.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, TidalStation.

- `DimensionValue(DimensionKind Kind, double Value = 0)`: A width, height or place: pixels, a share of the parent, or as large as the content; a plain number means pixels.
- `DimensionKind Kind`
- `double Value`
- `static DimensionValue Auto`
- `static DimensionValue MinContent`
- `static DimensionValue MaxContent`
- `static DimensionValue FitContent`
- `static DimensionValue Px(double pixels)`: This many logical pixels, which are larger than those of the screen when the system scales its windows.
- `static DimensionValue Percent(double percent)`: A share of the size of the parent: 100 for all of it.
- `bool IsIntrinsicKeyword`

## Edges

`record struct Edges : IEquatable<Edges>`

Four-side spacing: top, right, bottom, left.

Used in: Benchmark, LakeLights, StarCatch.

- `Edges(double Top, double Right, double Bottom, double Left)`: Four-side spacing: top, right, bottom, left.
- `double Top`
- `double Right`
- `double Bottom`
- `double Left`
- `static Edges Zero`
- `static Edges All(double value)`: The same on all four sides, in logical pixels; a plain number means the same.
- `static Edges Symmetric(double vertical, double horizontal)`

## FlexDirection

`enum FlexDirection`

How the children of a node follow each other.

Used in: Benchmark, FeatureGallery, LakeLights, StarCatch.

- `Row`: From left to right, which is the default.
- `Column`: From top to bottom.

## Gap

`record struct Gap : IEquatable<Gap>`

Spacing between rows and columns in a flex container.

Used in: Benchmark.

- `Gap(double Row, double Column)`: Spacing between rows and columns in a flex container.
- `double Row`
- `double Column`
- `static Gap Zero`
- `static Gap All(double value)`: The same between rows and between columns, in logical pixels; a plain number means the same.

## IUiBuildContext

`interface IUiBuildContext`

Build context supplying `IUiBuildContext.Memo` build boundaries and persistent `IUiBuildContext.State`.

Used in: Benchmark, LanternTrail, TidalStation.

- `UiNode Memo(string key, IReadOnlyList<object?> deps, Func<UiNode> build)` and 1 more: Builds the nodes of `build` only when a value in `deps` has changed, and takes those of the last time otherwise; `deps` has to name everything that they show.
- `UiStateStore State`

## IconName

`enum IconName`

All 135 bundled UI icons in the exact glyph order of the icon font.

Used in: TidalStation.

- `Add`
- `AddKeyframe`
- `Agent`
- `Animation`
- `Audio`
- `Avatar`
- `Back`
- `Brand`
- `Busy`
- `Camera`
- `CameraSpeed`
- `Check`
- `ChevronDown`
- `ChevronLeft`
- `ChevronRight`
- `ChevronUp`
- `Close`
- `Collider`
- `Command`
- `Component`
- `Connected`
- `Console`
- `Copy`
- `Cut`
- `Debug`
- `Delete`
- `Disconnected`
- `DragHandle`
- `Duplicate`
- `Entity`
- `Error`
- `Favorite`
- `File`
- `Filter`
- `Folder`
- `FolderOpen`
- `ForceField`
- `Forward`
- `FrameSelection`
- `Game`
- `Grid`
- `Help`
- `Hidden`
- `Hierarchy`
- `Home`
- `Info`
- `Inspector`
- `Joint`
- `Keyboard`
- `Keyframe`
- `Layout`
- `LightDirectional`
- `LightPoint`
- `LightSpot`
- `Link`
- `Lock`
- `LookAt`
- `Loop`
- `Material`
- `MaximizePanel`
- `Mesh`
- `Missing`
- `Model`
- `More`
- `MoreVertical`
- `Notifications`
- `OpenExternal`
- `Orbit`
- `Pan`
- `Paste`
- `Pause`
- `PickColor`
- `PickEntity`
- `Pin`
- `Play`
- `Profiler`
- `Record`
- `Redo`
- `Refresh`
- `Remove`
- `Rename`
- `Reset`
- `Resource`
- `RestorePanel`
- `Reveal`
- `RigidBody`
- `Rotate`
- `Save`
- `Scale`
- `Scene`
- `Script`
- `Search`
- `Select`
- `SelectArrows`
- `Settings`
- `Shader`
- `ShowFlags`
- `Skeleton`
- `SkipBack`
- `SkipForward`
- `Snap`
- `SnapAngle`
- `Sort`
- `SpaceLocal`
- `SpaceWorld`
- `Sprite`
- `Step`
- `Stop`
- `Success`
- `Tag`
- `Texture`
- `Theme`
- `ThemeEditor`
- `Transform`
- `Translate`
- `Undo`
- `Unlink`
- `Unlock`
- `Unpin`
- `Unsaved`
- `Up`
- `Vfx`
- `VfxCollision`
- `VfxOutput`
- `VfxShape`
- `VfxSpawn`
- `ViewGrid`
- `ViewList`
- `Viewport`
- `ViewportCells`
- `Visible`
- `Warning`
- `WindowMaximize`
- `WindowMinimize`
- `WindowRestore`

## JustifyContent

`enum JustifyContent`

Where the children of a node go along the direction in which they follow each other, when there is room left.

Used in: Benchmark, FeatureGallery, LakeLights.

- `Start`: At the beginning, which is the default.
- `Center`: In the middle.
- `End`: At the end.
- `SpaceBetween`: The room goes between them, none at the ends.
- `SpaceAround`: The room goes around each of them, so the ends get half of what is between two.
- `SpaceEvenly`: The room goes between them and at the ends in equal parts.

## OverflowMode

`enum OverflowMode`

`OverflowMode.Scroll` clips like `OverflowMode.Clip` and scrolls along `LayoutStyle.ScrollAxis`.

Used in: LakeLights.

- `Visible`
- `Clip`
- `Scroll`

## PositionMode

`enum PositionMode`

Whether a node stands in line with its siblings.

Used in: Benchmark, LakeLights, LanternTrail, TidalStation.

- `Relative`: In line with its siblings, which is the default; Left, Top, Right and Bottom move it from there, while its siblings stay.
- `Absolute`: Where Left, Top, Right and Bottom put it in its parent; its siblings leave no room for it.

## Radii

`record struct Radii : IEquatable<Radii>`

Corner radii: top-left, top-right, bottom-right, bottom-left.

Used in: Benchmark.

- `Radii(double TopLeft, double TopRight, double BottomRight, double BottomLeft)`: Corner radii: top-left, top-right, bottom-right, bottom-left.
- `double TopLeft`
- `double TopRight`
- `double BottomRight`
- `double BottomLeft`
- `static Radii Zero`
- `static Radii All(double value)`: The same at all four corners, in logical pixels; a plain number means the same.
- `bool IsZero`

## UiBorder

`record struct UiBorder : IEquatable<UiBorder>`

Inside border widths and color.

Used in: Benchmark, FeatureGallery, LakeLights, TidalStation.

- `UiBorder(Sides Widths, UiColor Color)`: Inside border widths and color.
- `Sides Widths`
- `UiColor Color`

## UiColor

`record struct UiColor : IEquatable<UiColor>`

sRGB RGBA color with straight-alpha components in `[0, 1]`.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, StarCatch, TidalStation.

- `UiColor(double R, double G, double B, double A)`: sRGB RGBA color with straight-alpha components in `[0, 1]`.
- `double R`
- `double G`
- `double B`
- `double A`
- `static UiColor Transparent`
- `static UiColor Black`
- `static UiColor White`: White, opaque.

## UiColorStop

`record struct UiColorStop : IEquatable<UiColorStop>`

Gradient color stop with `UiColorStop.Offset` in `[0, 1]`.

Used in: TidalStation.

- `UiColorStop(double Offset, UiColor Color)`: Gradient color stop with `UiColorStop.Offset` in `[0, 1]`.
- `double Offset`
- `UiColor Color`

## UiFill

`record struct UiFill : IEquatable<UiFill>`

A solid `UiColor` or `UiGradient` fill.

Used in: TidalStation.

- `UiColor Color`
- `UiGradient? Gradient`
- `bool IsGradient`
- `UiFill(UiColor color)` and 1 more

## UiGradient

`record UiGradient : IEquatable<UiGradient>`

Gradient fill interpolated in Oklab unless `UiGradient.Space` is `UiGradientSpace.Srgb`. Linear angles are CSS degrees (0 up, 90 right); radial center and radius are box fractions.

Used in: TidalStation.

- `UiGradient(UiGradientKind Kind, double Angle, <tuple> Center, <tuple> Radius, IReadOnlyList<UiColorStop> Stops, UiGradientSpace Space = Oklab)`: Gradient fill interpolated in Oklab unless `UiGradient.Space` is `UiGradientSpace.Srgb`. Linear angles are CSS degrees (0 up, 90 right); radial center and radius are box fractions.
- `UiGradientKind Kind`
- `double Angle`
- `<tuple> Center`
- `<tuple> Radius`
- `IReadOnlyList<UiColorStop> Stops`
- `UiGradientSpace Space`
- `static UiGradient Linear(double angle, IReadOnlyList<UiColorStop> stops, UiGradientSpace space = Oklab)`: Colors that change along a line; `angle` is where it goes in degrees, 0 up and 90 to the right, and each stop says from 0 to 1 where on it a color is reached.
- `static UiGradient Radial(<tuple> center, <tuple> radius, IReadOnlyList<UiColorStop> stops, UiGradientSpace space = Oklab)`

## UiIcons

`static class UiIcons`

Icon code-point and tone-color lookup helpers.

Used in: TidalStation.

- `int IconCodePoint(IconName name, int size)`: Returns the plane-15 code point for `name` at `size`.
- `UiIcon Icon(IconName name, int size = 16)`: Creates a validated `UiIcon` (16 px by default).
- `UiColor IconToneColor(DesignTokens tokens, IconTone tone)`: Resolves the semantic color for `tone` from `tokens`.

## UiImage

`record UiImage : IEquatable<UiImage>`

Image painted inside a node's box over its background.

Used in: LanternTrail.

- `UiImage(UiImageSource Source, UiImageFit Fit = Fill, UiImageSampling Sampling = Auto, bool Opaque = false, UiColor? Tint = null, UiNineSlice? NineSlice = null)`: Image painted inside a node's box over its background.
- `UiImageSource Source`
- `UiImageFit Fit`
- `UiImageSampling Sampling`
- `bool Opaque`
- `UiColor? Tint`
- `UiNineSlice? NineSlice`

## UiImageFit

`enum UiImageFit`

How a picture fills a node of another shape.

Used in: LanternTrail.

- `Fill`: It is stretched to the size of the node.
- `Contain`: All of it is visible, with room left on two sides.
- `Cover`: It fills the node, and what sticks out is cut off.
- `None`: It keeps its own size, in the middle.

## UiImageSampling

`enum UiImageSampling`

How a picture looks when it is not drawn at its own size.

Used in: LanternTrail.

- `Auto`: Sharp where its pixels meet those of the screen exactly, smooth elsewhere.
- `Linear`: Smooth.
- `Nearest`: With hard pixels, for pixel art.

## UiImageSource

`record UiImageSource : IEquatable<UiImageSource>`

What an image node shows: an explicit texture, a Window Texture, or uploaded RGBA pixels.

Used in: LanternTrail.

- `IGpuTexture? Texture`
- `UiWindowTextureRef? WindowTexture`
- `RgbaImage? Pixels`
- `string? CacheKey`
- `static UiImageSource FromTexture(IGpuTexture texture)`
- `static UiImageSource FromWindowTexture(string app, string window)`
- `static UiImageSource FromPixels(RgbaImage pixels, string cacheKey)`: A picture that the game made; `cacheKey` is its name, and other pixels need another name, because a picture that is on the screen is not read again.

## UiNode

`record UiNode : IEquatable<UiNode>`

A piece of the UI: a box with text, a picture or other nodes in it. A node never changes; to show something else, make another.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, StarCatch, TidalStation.

- `string? Key`: Its name among its siblings, which has to be unique there: by it a node stays the same one, with its focus and scrolling, when others come and go; without it its place counts.
- `UiRole? Role`: What it is, such as a button: that decides whether it can have the focus, and which keys work on it.
- `string? Name`: What it is called for tools and tests; it is not shown, and without it the text counts.
- `UiStyle? Style`: Its size, place, colors and the like.
- `UiVariants? Variants`: How it looks otherwise while the pointer is over it, or while it is pressed or focused.
- `UiStates? States`
- `UiText? Text`: A text; the node takes its size when it has none of its own.
- `UiTextInput? TextInput`: Makes the node a field to type in.
- `UiImage? Image`: A picture that fills the box as `UiImage.Fit` says.
- `UiIcon? Icon`: An icon in the middle of the box, in `UiStyle.Color`.
- `IReadOnlyList<UiVectorStroke>? VectorPaths`: Lines drawn over the box, with points in logical pixels from its top left; they take no room.
- `UiPortal? Portal`
- `UiTransitionMode? Transition`
- `bool LayoutTransition`
- `UiPresenceMode? Presence`
- `UiTooltip? Tooltip`
- `bool? Visible`
- `IReadOnlyList<UiNode>? Children`: The nodes in it; where they overlap, a later one is on top.
- `UiVirtual? Virtual`
- `bool? Interactive`
- `UiPointerEvents? PointerEvents`: Whether it can be under the pointer, as by default; `UiPointerEvents.None` for something that is only shown.
- `double? HitSlop`
- `bool PrimaryButtonOnly`: Leaves presses of the middle and right mouse button to what is behind it.
- `bool? Focusable`
- `string? Panel`
- `bool DefaultFocus`
- `bool AutoFocus`: Takes the keyboard when it appears.
- `UiDrag? Drag`
- `UiDrop? Drop`
- `UiHoverIntent? HoverIntent`
- `Action<UiPointerEvent>? OnClick`: Called when the node is clicked with the left mouse button or a finger, or when Enter or Space is pressed while it has the focus. Another button shows in `UiNode.OnPointerDown`.
- `Action<UiPointerEvent>? OnRightClick`
- `Action<UiPointerEvent>? OnPointerDown`
- `Action<UiPointerEvent>? OnPointerUp`
- `Action<UiPointerEvent>? OnPointerMove`
- `Action? OnPointerCancel`
- `Action<UiPointerEvent>? OnCapturePress`
- `Action? OnPointerEnter`
- `Action? OnPointerLeave`
- `Action<UiDragEvent>? OnDrag`
- `Action<UiWheelEvent>? OnWheel`
- `Action<UiKeyEvent>? OnKeyDown`
- `Action? OnFocus`
- `Action? OnBlur`

## UiOutline

`record struct UiOutline : IEquatable<UiOutline>`

Outer focus/highlight ring drawn `UiOutline.Offset` outside a node's box.

Used in: TidalStation.

- `UiOutline(double Width, double Offset, UiColor Color)`: Outer focus/highlight ring drawn `UiOutline.Offset` outside a node's box.
- `double Width`
- `double Offset`
- `UiColor Color`

## UiPaintStyle

`record UiPaintStyle : IEquatable<UiPaintStyle>`

Paint-only visual style properties; state variants may only change these so they never relayout.

Used in: FeatureGallery, LakeLights, LanternTrail, TidalStation.

- `UiFill? Background`: What fills the box: a color or a gradient; null keeps that of the style.
- `UiBorder? Border`
- `Radii? Radius`
- `UiOutline? Outline`
- `IReadOnlyList<UiShadow>? Shadows`
- `double? BackdropBlur`
- `double? Opacity`
- `UiColor? Color`
- `UiColor? ScrollbarColor`

## UiPlugin

`static class UiPlugin`

Registers the GPU UI system: `icicle.ui` Render Path, `icicle.ui.render` Render Feature, `UiRuntime` resource, `icicle.ui.input` consumption system, and `ui.*` RPCs.

Used in: LanternTrail, TidalStation.

- `string PluginId = "icicle.ui"`
- `string InputSystemId = "icicle.ui.input"`
- `ComponentInit[] UiHudCamera(IReadOnlyDictionary<string, object?>? cameraFields = null)`: Returns component initializers for a screen-space 2D HUD camera rendered at native resolution.
- `ComponentInit[] UiWorldCamera(int image, int width, int height, IReadOnlyDictionary<string, object?>? cameraFields = null)`: Returns component initializers for an offscreen 3D world-space UI camera targeting `icicle.image:<image>`.
- `SystemDefinition DrainUiInputSystem`
- `InspectionMethodDefinition FontsMethod`
- `InspectionMethodDefinition SurfacesMethod`
- `InspectionMethodDefinition TreeMethod`
- `PluginDefinition Plugin`: Brings `UiRuntime`, whose UI a camera with the fields of `UiPlugin.UiHudCamera` draws; a Project turns it on with `[plugins."icicle.ui"]` in `project.icicle`.

## UiPointerEvents

`enum UiPointerEvents`

Whether a node can be under the pointer.

Used in: TidalStation.

- `Auto`: It can when it shows or does something: the pointer then does not reach what is behind it.
- `None`: The pointer goes through it and through everything below it in the tree.

## UiRole

`enum UiRole`

Semantic control roles; 11 are focusable by default.

Used in: FeatureGallery, LakeLights, LanternTrail, TidalStation.

- `Button`
- `Checkbox`
- `Radio`
- `Switch`
- `Slider`
- `Textbox`
- `List`
- `ListItem`
- `Tree`
- `TreeItem`
- `Grid`
- `GridCell`
- `Menu`
- `MenuItem`
- `TabList`
- `Tab`
- `Toolbar`
- `RadioGroup`
- `Dialog`
- `Tooltip`
- `Separator`
- `Image`
- `Group`

## UiRuntime

`class UiRuntime : IDisposable, IResource<UiRuntime>`

Runtime registry connecting UI Surfaces to window HUD cameras, offscreen image cameras, and Host Input: routes each window's events to its HUD and 3D world panels, resolves cursor and IME ownership across surfaces, and projects world-panel IME rectangles into window coordinates.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, StarCatch, TidalStation.

- `static ResourceDefinition<UiRuntime> Resource`
- `GlyphAtlas Atlas`
- `UiRenderer? Renderer`
- `Func<string, string, IGpuTexture?>? WindowTextures`
- `double? Time`: Frame clock UI transitions advance by, in seconds; `null` snaps transitions immediately after a frame where neither step time nor host wall clock advanced.
- `UiRuntime(UiRuntimeOptions options)`
- `double Clock()`: Milliseconds of the UI frame clock used by input timers.
- `void Tick(double elapsed)`: Advances `UiRuntime.Time` once per step or redraw: by step elapsed time while simulation time moves (keeping Play deterministic), or by the host wall clock while paused / in edit mode.
- `void SetRenderer(UiRenderer? renderer)`: Replaces the active GPU `UiRenderer`, destroying the previous renderer and atlas texture; null leaves none.
- `UiSurface SetWindowUi(string windowId, UiTree tree, UiSurfaceOptions? options = null)`: Binds a UI tree to window `windowId`.
- `void SetWindowUi(string windowId, UiNode root)`: Shows `root` over the window, in place of what was there. For a score or a hint this is all it takes: call it whenever the text changes, or every Step. Nodes with the same `UiNode.Key` stay the same ones.
- `UiSurface SetImageUi(int image, UiTree tree)`: Binds a UI tree to offscreen image channel `icicle.image:<image>` for 3D world-space UI.
- `UiSurface? WindowSurface(string windowId)`: The UI that a window shows; null when it has none.
- `UiSurface? ImageSurface(int image)`: The UI that is drawn into this image, as for a screen in the world; null when it has none.
- `void RemoveWindowUi(string windowId)`: Takes the UI off the window; nothing happens when it has none.
- `void RemoveImageUi(int image)`
- `void RegisterWorldSurface(string id, WorldUiSurfaceOptions options)`: Registers an interactive 3D world-space UI quad panel so unconsumed pointer, wheel, and drop events are raycasted and forwarded to its bound image surface.
- `bool UnregisterWorldSurface(string id)`
- `UiSurface? SurfaceFor(CameraView view, Func<Entity, int?> resolveImage)`: Resolves the bound UI surface for `view` (window HUD, else offscreen image).
- `static <tuple>? UnprojectWindowRay(CameraView view, double x, double y)`: Unprojects a window pixel coordinate through `view` into a normalized world-space ray.
- `void DrainHostInput(InputFrameStore? frame = null)`: Dispatches the step's Host input events to bound 2D HUD and 3D world UI surfaces.
- `int QueueInput(IReadOnlyList<HostInputEvent> events)`: Queues synthetic events for the next frame's dispatch and returns the waiting count.
- `UiSurfacesReport DescribeSurfaces()`: Summarizes every bound window HUD, offscreen image UI, and 3D world panel surface.
- `JsonObject DescribeSurfacesJson()`
- `void Destroy()`
- `void Dispose()`

## UiShadow

`record struct UiShadow : IEquatable<UiShadow>`

Drop or inset box-shadow layer.

Used in: TidalStation.

- `UiShadow(double X, double Y, double Blur, double Spread, UiColor Color, bool Inset = false)`: Drop or inset box-shadow layer.
- `double X`
- `double Y`
- `double Blur`
- `double Spread`
- `UiColor Color`
- `bool Inset`

## UiStyle

`record UiStyle : IEquatable<UiStyle>`

Combined layout, paint, and cursor style for a `UiNode`.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, StarCatch, TidalStation.

- `static UiStyle Empty`
- `FlexDirection? FlexDirection`: How the children follow each other: in a row by default.
- `DimensionValue? Width`: How wide the node is; null for as wide as its content, or as its parent where that stretches it.
- `DimensionValue? Height`: How high the node is; null for as high as its content, or as its parent where that stretches it.
- `DimensionValue? MinWidth`
- `DimensionValue? MaxWidth`: The node takes no more than this, however wide its content is.
- `DimensionValue? MinHeight`
- `DimensionValue? MaxHeight`: The node takes no more than this, however high its content is.
- `double? FlexGrow`: The share of the room left over that the node takes, by the side of what its neighbours have here; 0 takes none.
- `double? FlexShrink`
- `DimensionValue? FlexBasis`
- `JustifyContent? JustifyContent`: Where the children go along the direction in which they follow each other: at the beginning by default.
- `AlignItems? AlignItems`: Where the children go across that direction: they fill the node by default.
- `AlignSelf? AlignSelf`
- `FlexWrap? FlexWrap`
- `AlignContent? AlignContent`
- `Edges? Padding`: Room between the edges of the node and its content, in logical pixels.
- `Edges? Margin`: Room around the node, in logical pixels. A negative number moves it over its neighbour.
- `Gap? Gap`: Room between the children, in logical pixels.
- `PositionMode? Position`: Whether the node stands in line with its siblings, as by default, or only where `UiStyle.Left`, `UiStyle.Top`, `UiStyle.Right` and `UiStyle.Bottom` put it.
- `DimensionValue? Top`: How far the node is from the top of its parent with `PositionMode.Absolute`, else how far it moves down.
- `DimensionValue? Right`: How far the node is from the right edge of its parent with `PositionMode.Absolute`, else how far it moves to the left.
- `DimensionValue? Bottom`: How far the node is from the bottom of its parent with `PositionMode.Absolute`, else how far it moves up.
- `DimensionValue? Left`: How far the node is from the left edge of its parent with `PositionMode.Absolute`, else how far it moves to the right.
- `OverflowMode? Overflow`: What becomes of content that is larger than the node: it is seen all the same by default, or cut off, or can be scrolled.
- `ScrollAxis? ScrollAxis`
- `UiFill? Background`: What fills the box: a color or a gradient; nothing by default.
- `UiBorder? Border`: Lines along the edges, drawn inside the box: they take no room from the content.
- `Radii? Radius`: How round the corners are, in logical pixels.
- `UiOutline? Outline`: A ring around the box, drawn over what is beside it: it takes no room.
- `IReadOnlyList<UiShadow>? Shadows`: Shadows that the box throws on what is behind it.
- `double? BackdropBlur`
- `double? Opacity`
- `UiColor? Color`: The color of text, icons and drawn lines, here and in the nodes below that set none; white by default.
- `UiColor? ScrollbarColor`
- `string? Cursor`: The pointer over the node, by its name in CSS, such as `pointer` or `text`.
- `LayoutStyle ToLayoutStyle(bool forceNoShrink = false)`
- `UiStyle WithPaint(UiPaintStyle variant)`: Overlays non-null paint properties of `variant` without changing layout fields.

## UiSurface

`class UiSurface`

Complete UI input state machine paired with a `UiTree`: rounded-box picking, bubbling, pointer capture/lock, multi-click detection, hover intents with submenu safe triangles, Panel focus scopes, 7 composite roving widgets with type-ahead, strict keyboard routing, clipboard, drag-and-drop with edge auto-scrolling and OS file drops, and timed tooltips.

Used in: Benchmark, TidalStation.

- `static double ClickIntervalMs = 400`
- `static double ClickDistancePx = 4`
- `UiTree Tree`: The nodes that it shows.
- `string WindowId`
- `IGpuTexture? SeparateOutput`
- `bool PublishOverlay`
- `UiKeyRouting KeyRouting`
- `Func<UiDragPayload, UiNode> DragPreview`
- `UiSurface(UiTree tree, UiSurfaceOptions? options = null)`
- `bool HoldsPointer`
- `bool HoldsKeys`
- `bool TakesText`: Whether a text field has the focus.
- `long FocusedAt`
- `UiInputState State`
- `int Revision`: Increments whenever paint-relevant interaction state changes.
- `static string FormatChord(string key, string code, InputModifier modifiers)`: Formats a canonical chord string `[Ctrl+][Alt+][Shift+][Meta+]<Key>`.
- `static bool InSafeTriangle(<tuple> p, <tuple> apex, LayoutRect rect)`: Whether `p` lies inside the triangle from `apex` to the nearest vertical edge of `rect`.
- `static UiNode DefaultDragPreview(UiDragPayload payload)`: Default capsule preview carrying the drag payload's label.
- `void SubmitText()`: Submits the focused single-line text field unless it resides inside a Portal.
- `void EndText(string? panel = null)`: Ends the inline edit under way, or only one in `panel`, as leaving the field does; the field keeps the focus. Typing in a field without `UiTextInput.OnCommit`, like a filter, goes on.
- `string DisplayTextFor(LaidOutUiNode entry)`: Visual text for a text input node, including inline IME preedit when composing.
- `bool Dispatch(HostInputEvent ev, IHostInput? hostInput = null)`: Dispatches one normalized Host input event in logical tree pixels; returns whether the UI consumed it.
- `bool Update(IHostInput? hostInput = null)`: Advances per-frame timers (safe triangle grace, hover intents, tooltips, caret blink, drag auto-scroll).
- `void Copy(string text)`
- `Task<string> PasteAsync(CancellationToken cancellationToken = default(CancellationToken))`
- `void Focus(string? id, UiInputModality modality = Keyboard)`
- `string? FocusedPanel()`
- `void FocusIndex(string listId, int index, UiInputModality modality = Keyboard)`: Scrolls an item of a virtual list or grid into view and focuses it, once it is built.
- `LaidOutUiNode? Pick(double x, double y)`: Picks the topmost node catching pointer events at `(x, y)` above `UiTree.ModalFloor`.
- `bool CancelGesture()`: Cancels an active drag or captured pointer gesture; returns whether one was active.
- `void RefreshDragPreview()`
- `void Retarget()`
- `bool CyclePanels(bool back)`
- `bool FollowKey(KeyInputEvent e, bool used)`: Tracks pressed keys and returns true when a standalone Alt key is released.

## UiText

`record UiText : IEquatable<UiText>`

Text attached to a UI node: plain string or rich spans, style, and wrapping/truncation options.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, StarCatch, TidalStation.

- `string? Text`
- `IReadOnlyList<TextSpan>? Spans`
- `TextStyle Style`
- `bool Verbatim`
- `TextWrap? Wrap`
- `int? MaxLines`
- `TextOverflow Overflow`
- `TextAlign Align`
- `UiText(string content, TextStyle style, bool Verbatim = false, TextWrap? Wrap = null, int? MaxLines = null, TextOverflow Overflow = Ellipsis, TextAlign Align = Start)` and 1 more
- `string PlainText`: Concatenated plain string of `UiText.Text` or `UiText.Spans`.
- `static TextLayout LayoutUiText(TextEngine engine, UiText text, double? maxWidth, string? locale = null)`: Lays out `text` at `maxWidth`; falls back to `locale` when style lacks a lang.
- `static LayoutMeasure UiTextMeasure(TextEngine engine, UiText text, string? locale = null)`: Creates a cached `LayoutMeasure` delegate for a text leaf node.

## UiTextInput

`record UiTextInput : IEquatable<UiTextInput>`

Editable text field configuration; in-flight typed text lives in `UiTree.State`.

Used in: LakeLights.

- `string Value`: What the field shows. What is typed over it stays until this changes.
- `TextStyle? Style`: The font and the size of the text.
- `string? Placeholder`: Shown faintly while the field is empty.
- `bool Multiline`
- `UiColor? SelectionColor`
- `bool? SelectOnFocus`
- `Action<string>? OnChange`: Told the whole text after every change.
- `Action<string>? OnSubmit`
- `Action? OnEscape`
- `Func<string, bool>? OnCommit`: Makes the field an inline edit: what is typed is a draft that lasts only as long as the edit. Enter, Tab, a click elsewhere, `UiSurface.EndText` and the field going away hand over a draft that differs from `UiTextInput.Value`; Escape drops it. Answers `false` for text that is no good value: Enter then leaves it in the field, and leaving drops it and calls `UiTextInput.OnReverted`.
- `Action? OnReverted`
- `Action<bool>? OnEnded`: The inline edit is over; told `true` when a key ended it, so the focus is still on the field and stays there. Without this, Escape also leaves the field.

## UiTree

`class UiTree`

Declarative UI tree supporting memoized `BuildBoundary` subtrees, stale-boundary verification, 5-layer Portals, virtualized lists and grids, smooth scrolling, and incremental GPU instance emission.

Used in: Benchmark, FeatureGallery, LanternTrail, TidalStation.

- `static string DragPreviewPortalId = "~drag"`
- `static string TooltipPortalId = "~tooltip"`
- `static double CaretRoom = 2`
- `static double MinScale = 0.5`
- `static double MaxScale = 2.5`
- `static UiLayer[] Layers`
- `double Width`: The width in logical pixels, which each drawing takes from the window.
- `double Height`: The height in logical pixels, which each drawing takes from the window.
- `double SystemScale`
- `UiStateStore State`
- `UiAnimationStore Motion`
- `Func<UiTooltip, UiNode>? TooltipView`
- `string? Locale`
- `double Time`
- `double WheelStep`
- `double ScrollT95`
- `bool CheckBoundaries`: When `true` (or when `ICICLE_CHECK_BOUNDARIES` is set in the environment and this property was not explicitly set), reused Build Boundaries are rebuilt and diffed against their cached output.
- `double Scale`: How many pixels of the window one logical pixel takes: divide the place of an input event by it to find a node.
- `IReadOnlyList<LaidOutUiNode> PaintList`
- `int ModalFloor`
- `TextEngine? TextEngine`
- `UiTree(UiNode root, double width = 0, double height = 0, double scale = 1)`
- `UiTree(UiBuild build, double width = 0, double height = 0, double scale = 1, Action<Action>? scope = null)`: A tree made by `build`. Every call that makes Nodes runs in `scope`, also for the items of virtual lists and grids, which are built only while laying out.
- `UiNode Root`
- `void Invalidate()`: Has a tree made by a function build its nodes again before the next drawing: call it whenever something that they show has changed.
- `void SetViewport(double width, double height)`
- `void SetScale(double scale)`
- `static UiNode VirtualList(string key, int count, double rowHeight, Func<int, UiNode> row, int? overscan = null, UiStyle? style = null, Func<int, string>? label = null)`: Creates a vertically scrolling virtual list (default overscan 6).
- `static UiNode VirtualGrid(string key, int count, double cellWidth, double cellHeight, Func<int, UiNode> cell, double gap = 0, int? overscan = null, UiStyle? style = null, Func<int, string>? label = null)`: Creates a vertically scrolling virtual grid of fixed-size cells (default overscan 2).
- `static double TextScroll(UiTree tree, string id)`: Horizontal scroll offset kept by a focused single-line text box.
- `static UiTextFieldLayout? TextFieldLayout(TextEngine engine, LaidOutUiNode entry, string content, string? locale = null, double scrollX = 0)`: Lays out a text field's contents in window logical coordinates.
- `static <tuple> PlacePortal(LayoutRect anchor, double width, double height, double viewportWidth, double viewportHeight, UiPlacement placement, double offset = 4, bool flip = true, double shift = 8)`: Places a Portal beside `anchor`, flipping when space is tighter and shifting inside `shift`.
- `bool Build()`: Re-runs the build callback if invalidated; returns whether a build occurred.
- `IReadOnlyList<LaidOutUiNode> Layout(TextEngine? engine = null)`: Builds when stale, mounts and lays out base tree and all Portals in layer/open order.
- `<tuple> ScrollPosition(string id)`
- `void ScrollTo(string id, double x, double y, bool smooth = false)`
- `void ScrollBy(string id, double dx, double dy, bool smooth = false)`
- `void ScrollIntoView(string id, UiScrollAlign align = Nearest)`
- `bool Wheel(LaidOutUiNode? target, double x, double y, double dx, double dy, InputModifier modifiers)`
- `void SetDragPreview(UiNode? node, <tuple> at = default(<tuple>))`
- `void ShowTooltip(string? anchor, bool instant = false)`
- `UiTooltip? CutText(LaidOutUiNode entry)`
- `int? VirtualIndexOf(string id)`
- `void ScrollToIndex(string id, int index, UiScrollAlign align = Nearest)`: Brings an item of a virtual list or grid into view; one in view stays where it is.
- `Action<double, double>? PressScrollbar(double x, double y)`: Handles a primary press on an overlay scrollbar thumb or track; returns a drag handler when hit.
- `LaidOutUiNode? FindLayout(string id)`
- `UiNode? FindNode(string id)`
- `LaidOutUiNode? FindKey(string key)` and 1 more
- `UiPaintResult Paint(UiInstanceList list, UiPaintTarget target)`: Builds, lays out, and paints into `list` in device pixels when inputs changed.

## UiVariants

`record UiVariants : IEquatable<UiVariants>`

Paint-only overrides applied in order: Hover → Press → DropTarget → FocusVisible.

Used in: FeatureGallery, LakeLights, LanternTrail, TidalStation.

- `UiPaintStyle? Hover`: How the node looks while the pointer is over it or a node below it; null for no change.
- `UiPaintStyle? Press`: How the node looks while it is pressed, on top of `UiVariants.Hover`; null for no change.
- `UiPaintStyle? DropTarget`
- `UiPaintStyle? FocusVisible`

## UiVectorStroke

`record UiVectorStroke : IEquatable<UiVectorStroke>`

Anti-aliased GPU polyline or quadratic Bezier stroke in node-local logical coordinates.

Used in: TidalStation.

- `UiVectorStroke(IReadOnlyList<<tuple>> Points, double? Width = null, UiColor? Color = null, bool Closed = false, UiStrokeCap Cap = Round, UiStrokeCurve Curve = None)`: Anti-aliased GPU polyline or quadratic Bezier stroke in node-local logical coordinates.
- `IReadOnlyList<<tuple>> Points`
- `double? Width`
- `UiColor? Color`
- `bool Closed`
- `UiStrokeCap Cap`
- `UiStrokeCurve Curve`

## WorldUiSurfaceOptions

`record WorldUiSurfaceOptions : IEquatable<WorldUiSurfaceOptions>`

Registration descriptor for an interactive 3D world-space UI quad panel.

Used in: FeatureGallery.

- `int Image`: Offscreen `icicle.image:<image>` channel whose UI, bound via `UiRuntime.SetImageUi`, it shows.
- `Entity? Entity`: Entity carrying `icicle.GlobalTransform` for the 3D panel (or supply `WorldUiSurfaceOptions.Transform`).
- `IReadOnlyList<double>? Transform`: Explicit row-major 3x4 affine world transform used when `WorldUiSurfaceOptions.Entity` is omitted.
- `double Width`: Quad width in world meters.
- `double Height`: Quad height in world meters.
- `string Window`: Window whose 3D `CameraView` casts rays onto this panel; defaults to `"main"`.
- `Entity? Camera`: Specific 3D camera entity to raycast from; defaults to the window's first non-UI view.
- `bool DoubleSided`: Whether rays hitting the back (-Z) face are accepted; defaults to `false`.
