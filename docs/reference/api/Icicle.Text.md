# Icicle.Text

The types of `Icicle.Text` that a Game uses. Written by a test from the comments in the sources, do not edit.

- [TextAlign](#textalign): Where the lines of a text go in the width that they have.
- [TextStyle](#textstyle): How text is shaped and how tall its lines are; sizes are logical pixels.
- [TextWrap](#textwrap): Where a line that is too long goes on in the next one.

## TextAlign

`enum TextAlign`

Where the lines of a text go in the width that they have.

Used in: LakeLights, LanternTrail, TidalStation.

- `Start`: At the left, also for a script that reads from right to left.
- `Center`: In the middle.
- `End`: At the right.

## TextStyle

`record TextStyle : IEquatable<TextStyle>`

How text is shaped and how tall its lines are; sizes are logical pixels.

Used in: Benchmark, FeatureGallery, LakeLights, LanternTrail, StarCatch, TidalStation.

- `TextStyle(string Family, double Size, double LineHeight, double? Weight = null, IReadOnlyList<string>? Features = null, string? Lang = null)`: How text is shaped and how tall its lines are; sizes are logical pixels.
- `string Family`
- `double Size`
- `double LineHeight`
- `double? Weight`
- `IReadOnlyList<string>? Features`
- `string? Lang`
- `ShapeStyle ToShapeStyle()`

## TextWrap

`enum TextWrap`

Where a line that is too long goes on in the next one.

Used in: LakeLights.

- `None`
- `Word`: Between two words.
- `Anywhere`: At any letter.
