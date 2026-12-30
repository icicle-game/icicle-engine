using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Text;
using Icicle.UI;

/// <summary>Shows the screen with the button. The Entity's Mesh has the image as its texture, and clicks on it reach the button.</summary>
[IcicleComponent("gallery.Panel")]
public partial struct PanelComponent
{
    [IcicleField(Default = 2.7f)] public float Width;
    [IcicleField(Default = 1.7f)] public float Height;
}

/// <summary>Circles the origin, in front of the screen and behind it.</summary>
[IcicleComponent("gallery.Circle")]
public partial struct CircleComponent
{
    [IcicleField(Default = 1.55f)] public float Radius;
    [IcicleField(Default = 0.75f)] public float Speed;
}

/// <summary>A screen in the world: a second Camera draws the UI into an image, and the image is the texture of a Mesh.</summary>
public static class WorldUi
{
    public static IDefinedEntry[] Entries => [PanelComponent.Definition, CircleComponent.Definition, PanelSystem, CircleSystem];

    private static readonly SystemDefinition PanelSystem = SystemDefinition.Define(
        "gallery.panel",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["panels"] = SystemParam.Query([QueryTerm.Read(PanelComponent.Definition)]),
            ["ui"] = SystemParam.Res(UiRuntime.Resource),
        },
        run: static ctx =>
        {
            var ui = ctx.Resource<UiRuntime>("ui");
            ctx.Query("panels").ForEach((entity, row) =>
            {
                if (ui.ImageSurface(0) is null) ui.SetImageUi(0, Counter());
                var panel = row.Get(PanelComponent.Definition);
                ui.RegisterWorldSurface("gallery.panel", new WorldUiSurfaceOptions { Image = 0, Entity = entity, Width = panel.Width, Height = panel.Height });
            });
        });

    private static UiTree Counter()
    {
        var clicks = 0;
        UiTree? tree = null;
        return tree = new UiTree(_ => new UiNode
        {
            Key = "screen",
            Style = new UiStyle
            {
                Width = DimensionValue.Percent(100), Height = DimensionValue.Percent(100), Gap = 28,
                FlexDirection = FlexDirection.Column, AlignItems = AlignItems.Center, JustifyContent = JustifyContent.Center,
                Background = new UiColor(0.05, 0.08, 0.13, 1), Border = new UiBorder(4, new UiColor(0.35, 0.72, 0.95, 1)),
            },
            Children =
            [
                new UiNode { Key = "count", Text = new UiText($"Pressed {clicks} times", new TextStyle("ui", 30, 40)), Style = new UiStyle { Color = UiColor.White } },
                new UiNode
                {
                    Key = "press",
                    Role = UiRole.Button,
                    Name = "Press",
                    OnClick = _ =>
                    {
                        clicks++;
                        tree!.Invalidate();
                    },
                    Style = new UiStyle
                    {
                        Width = 220, Height = 72, Radius = 12, FlexDirection = FlexDirection.Row, AlignItems = AlignItems.Center,
                        JustifyContent = JustifyContent.Center, Background = new UiColor(0.16, 0.5, 0.78, 1), Color = UiColor.White,
                    },
                    Variants = new UiVariants { Hover = new UiPaintStyle { Background = new UiColor(0.24, 0.62, 0.92, 1) } },
                    Children = [new UiNode { Key = "label", Text = new UiText("Press", new TextStyle("ui", 28, 36)) }],
                },
            ],
        }, 512, 320);
    }

    private static readonly SystemDefinition CircleSystem = SystemDefinition.Define(
        "gallery.circle",
        on: CoreSchedules.Update,
        paramsMap: new()
        {
            ["circling"] = SystemParam.Query([QueryTerm.Read(CircleComponent.Definition), QueryTerm.Write(CoreComponents.Transform)]),
            ["time"] = SystemParam.Res(CoreResources.Time),
        },
        run: static ctx =>
        {
            var elapsed = ctx.Resource<TimeData>("time").Elapsed;
            ctx.Query("circling").ForEach((_, row) =>
            {
                var (circle, at) = (row.Get(CircleComponent.Definition), row.Get(CoreComponents.Transform));
                var angle = elapsed * circle.Speed;
                row.Set(CoreComponents.Transform, at with
                {
                    Translation = new Vector3(MathF.Cos(angle) * circle.Radius, at.Translation.Y, MathF.Sin(angle) * circle.Radius),
                    Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -angle).AsVector4(),
                });
            });
        });
}
