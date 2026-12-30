using System;
using System.Numerics;
using Icicle.Core;
using Icicle.Text;
using Icicle.UI;

/// <summary>Shows the screen with the button. The Entity's Mesh has the image as its texture, and clicks on it reach the button.</summary>
[IcicleComponent("gallery.Panel")]
public partial struct Panel
{
    public float Width = 2.7f;
    public float Height = 1.7f;
}

/// <summary>Circles the origin, in front of the screen and behind it.</summary>
[IcicleComponent("gallery.Circle")]
public partial struct Circle
{
    public float Radius = 1.55f;
    public float Speed = 0.75f;
}

/// <summary>A screen in the world: a second Camera draws the UI into an image, and the image is the texture of a Mesh.</summary>
public static class WorldUi
{
    public static IDefinedEntry[] Entries => [Panel.Definition, Circle.Definition, PanelSystem, CircleSystem];

    private static readonly SystemDefinition PanelSystem = SystemDefinition.Define(
        "gallery.panel",
        on: CoreSchedules.Update,
        run: static (UiRuntime ui, Query<Panel> panels) =>
        {
            foreach (var (entity, panel) in panels)
            {
                if (ui.ImageSurface(0) is null) ui.SetImageUi(0, Counter());
                ui.RegisterWorldSurface("gallery.panel", new WorldUiSurfaceOptions { Image = 0, Entity = entity, Width = panel.Width, Height = panel.Height });
            }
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
        run: static (TimeData time, Query<Circle, Mut<Transform>> circling) =>
        {
            foreach (var (circle, at) in circling)
            {
                var angle = time.Elapsed * circle.Speed;
                at.Value = at.Value with
                {
                    Translation = new Vector3(MathF.Cos(angle) * circle.Radius, at.Value.Translation.Y, MathF.Sin(angle) * circle.Radius),
                    Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, -angle),
                };
            }
        });
}
