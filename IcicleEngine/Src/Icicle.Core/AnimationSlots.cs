using System.Numerics;

namespace Icicle.Core;

/// <summary>One clip a state machine wants playing this frame, at a weight and speed.</summary>
internal readonly record struct DesiredSlot(uint ClipHandle, float Weight, float Speed, uint PlayerMode);

/// <summary>
/// Playback slots of <c>icicle.AnimationPlayer</c> (4 slots) and <c>icicle.AnimationLayers</c> (3 layers of 4 slots plus
/// per-layer state), read and written in place over a row's words without allocating. Owns the word layout and default
/// masks, when a slot is live, advancing slots, reconciling slots with a desired list, and the slot-choosing policies.
/// </summary>
internal static class AnimationSlots
{
    public const int Count = 4;

    private static readonly Layout PlayerLayout = new(AnimationComponents.AnimationPlayer.Schema);
    private static readonly Layout LayersLayout = new(AnimationComponents.AnimationLayers.Schema);

    private static readonly ComponentSchema LayersSchema = AnimationComponents.AnimationLayers.Schema;
    private static readonly int StateIndexOff = LayersSchema.GetField("stateIndex").WordOffset;
    private static readonly uint[] StateIndexMask = LayersSchema.GetField("stateIndex").Field.Mask!;
    private static readonly int NextStateIndexOff = LayersSchema.GetField("nextStateIndex").WordOffset;
    private static readonly uint[] NextStateIndexMask = LayersSchema.GetField("nextStateIndex").Field.Mask!;
    private static readonly int StateTimeOff = LayersSchema.GetField("stateTime").WordOffset;
    private static readonly int TransTimeOff = LayersSchema.GetField("transitionTime").WordOffset;
    private static readonly int TransDurOff = LayersSchema.GetField("transitionDuration").WordOffset;
    private static readonly int LayerWeightOff = LayersSchema.GetField("layerWeight").WordOffset;
    private static readonly uint[] LayerWeightMask = LayersSchema.GetField("layerWeight").Field.Mask!;
    private static readonly int BlendModeOff = LayersSchema.GetField("blendMode").WordOffset;
    private static readonly FieldSchema BlendModeItem = LayersSchema.GetField("blendMode").Field.Element!;

    /// <summary>True when a slot holding <paramref name="clip"/> at <paramref name="weight"/> is sampled and emits events.</summary>
    public static bool IsLive(uint clip, float weight) => clip != 0u && weight > 0f && float.IsFinite(weight);

    /// <summary>The layer weight sampling and events use: non-finite reads as 0, the rest clamps to [0, 1].</summary>
    public static float EffectiveLayerWeight(float raw) => float.IsFinite(raw) ? Math.Clamp(raw, 0f, 1f) : 0f;

    public static SlotGroup Player(Span<uint> words, int rowBase) => new(words, rowBase, PlayerLayout, 0, 0u, true);

    public static LayerRow Layers(Span<uint> words, int rowBase) => new(words, rowBase);

    /// <summary>A view over <paramref name="entity"/>'s live Animation Player row; throws when it has none.</summary>
    public static SlotGroup Player(World world, Entity entity) =>
        Player(LiveRow(world, entity, AnimationComponents.AnimationPlayer, out var rowBase), rowBase);

    /// <summary>A view over <paramref name="entity"/>'s live Animation Layers row; throws when it has none.</summary>
    public static LayerRow Layers(World world, Entity entity) =>
        Layers(LiveRow(world, entity, AnimationComponents.AnimationLayers, out var rowBase), rowBase);

    /// <summary>The Animation Player row at <paramref name="rowBase"/>.</summary>
    public static AnimationPlayerData ReadPlayer(ReadOnlySpan<uint> words, int rowBase)
    {
        var clip = rowBase + PlayerLayout.Clip;
        var speed = rowBase + PlayerLayout.Speed;
        var mask = PlayerLayout.SpeedMask;
        var mode = rowBase + PlayerLayout.Mode;
        return new AnimationPlayerData(
            words[clip], words[clip + 1], words[clip + 2], words[clip + 3],
            Vec(words, rowBase + PlayerLayout.Time),
            new Vector4(Bits(words[speed] ^ mask[0]), Bits(words[speed + 1] ^ mask[1]), Bits(words[speed + 2] ^ mask[2]), Bits(words[speed + 3] ^ mask[3])),
            Vec(words, rowBase + PlayerLayout.Weight),
            Vec(words, rowBase + PlayerLayout.Rate),
            words[mode], words[mode + 1], words[mode + 2], words[mode + 3]);
    }

    /// <summary>Stores <paramref name="v"/>, bit for bit, as the Animation Player row at <paramref name="rowBase"/>.</summary>
    public static void WritePlayer(Span<uint> words, int rowBase, in AnimationPlayerData v)
    {
        var clip = rowBase + PlayerLayout.Clip;
        words[clip] = v.Clip0;
        words[clip + 1] = v.Clip1;
        words[clip + 2] = v.Clip2;
        words[clip + 3] = v.Clip3;
        SetVec(words, rowBase + PlayerLayout.Time, v.Time);
        var speed = rowBase + PlayerLayout.Speed;
        SetVec(words, speed, v.Speed);
        for (var s = 0; s < Count; s++) words[speed + s] ^= PlayerLayout.SpeedMask[s];
        SetVec(words, rowBase + PlayerLayout.Weight, v.Weight);
        SetVec(words, rowBase + PlayerLayout.Rate, v.WeightRate);
        var mode = rowBase + PlayerLayout.Mode;
        words[mode] = v.Mode0;
        words[mode + 1] = v.Mode1;
        words[mode + 2] = v.Mode2;
        words[mode + 3] = v.Mode3;
    }

    /// <summary>
    /// Copies <paramref name="entity"/>'s row of <paramref name="component"/> into <paramref name="row"/>, or all zero
    /// words (the schema defaults) when it has none, for an edit committed with <see cref="World.SetRawWords"/>.
    /// </summary>
    public static void CopyRow(World world, Entity entity, ComponentDefinition component, Span<uint> row)
    {
        var (archetype, chunk, at) = world.LocateOrThrow(entity);
        row.Clear();
        if (!archetype.TryGetSlot(component, out var slot)) return;
        var col = chunk.GetColumn(slot);
        col.Words.Slice(at * col.StrideWords, col.StrideWords).CopyTo(row);
    }

    private static Span<uint> LiveRow(World world, Entity entity, ComponentDefinition component, out int rowBase)
    {
        var (archetype, chunk, at) = world.LocateOrThrow(entity);
        if (!archetype.TryGetSlot(component, out var slot))
            throw new InvalidOperationException($"Entity {entity} has no {component.Id}.");
        var col = chunk.GetColumn(slot);
        rowBase = at * col.StrideWords;
        return col.Words;
    }

    private static float Bits(uint word) => BitConverter.UInt32BitsToSingle(word);

    private static uint Word(float value) => FieldSchema.FloatToCanonicalBits(value);

    private static Vector4 Vec(ReadOnlySpan<uint> words, int at) =>
        new(Bits(words[at]), Bits(words[at + 1]), Bits(words[at + 2]), Bits(words[at + 3]));

    private static void SetVec(Span<uint> words, int at, Vector4 v)
    {
        words[at] = BitConverter.SingleToUInt32Bits(v.X);
        words[at + 1] = BitConverter.SingleToUInt32Bits(v.Y);
        words[at + 2] = BitConverter.SingleToUInt32Bits(v.Z);
        words[at + 3] = BitConverter.SingleToUInt32Bits(v.W);
    }

    private static void CheckSlot(int slot)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(slot, Count);
    }

    internal sealed class Layout(ComponentSchema schema)
    {
        public readonly int Clip = schema.GetField("clip").WordOffset;
        public readonly int Time = schema.GetField("time").WordOffset;
        public readonly int Speed = schema.GetField("speed").WordOffset;
        public readonly uint[] SpeedMask = schema.GetField("speed").Field.Mask!;
        public readonly int Weight = schema.GetField("weight").WordOffset;
        public readonly int Rate = schema.TryGetField("weightRate", out var rate) ? rate.WordOffset : -1;
        public readonly int Mode = schema.GetField("mode").WordOffset;
        public readonly FieldSchema ModeItem = schema.GetField("mode").Field.Element!;
    }

    /// <summary>The 4 playback slots of the Animation Player, or of one Animation Layer.</summary>
    internal readonly ref struct SlotGroup
    {
        private readonly Span<uint> _w;
        private readonly int _clip, _time, _speed, _weight, _rate, _mode, _first;
        private readonly uint[] _speedMask;
        private readonly FieldSchema _modeItem;
        private readonly uint _layer;
        private readonly bool _layerLive;

        internal SlotGroup(Span<uint> words, int rowBase, Layout layout, int first, uint layer, bool layerLive)
        {
            _w = words;
            var b = rowBase + first;
            _clip = b + layout.Clip;
            _time = b + layout.Time;
            _speed = b + layout.Speed;
            _weight = b + layout.Weight;
            _rate = layout.Rate < 0 ? -1 : b + layout.Rate;
            _mode = b + layout.Mode;
            _first = first;
            _speedMask = layout.SpeedMask;
            _modeItem = layout.ModeItem;
            _layer = layer;
            _layerLive = layerLive;
        }

        public uint Clip(int s) => _w[_clip + s];
        public float Time(int s) => Bits(_w[_time + s]);
        public float Speed(int s) => Bits(_w[_speed + s] ^ _speedMask[_first + s]);
        public float Weight(int s) => Bits(_w[_weight + s]);
        public float WeightRate(int s) => _rate < 0 ? 0f : Bits(_w[_rate + s]);
        public bool Loops(int s) => _w[_mode + s] == 0u;

        /// <summary>True when slot <paramref name="s"/> is sampled and emits events: its clip, its weight and its layer's weight are all live.</summary>
        public bool IsLive(int s) => _layerLive && AnimationSlots.IsLive(Clip(s), Weight(s));

        private void SetSpeed(int s, float speed) => _w[_speed + s] = Word(speed) ^ _speedMask[_first + s];

        private void SetRate(int s, float rate)
        {
            if (_rate >= 0) _w[_rate + s] = Word(rate);
        }

        private void Set(int s, uint clip, float time, float speed, float weight, uint mode)
        {
            _w[_clip + s] = clip;
            _w[_time + s] = Word(time);
            SetSpeed(s, speed);
            _w[_weight + s] = Word(weight);
            _w[_mode + s] = mode;
        }

        private uint ModeWord(string mode)
        {
            Span<uint> word = stackalloc uint[1];
            _modeItem.Write(word, 0, mode);
            return word[0];
        }

        /// <summary>
        /// Advances every slot holding a loaded clip by <paramref name="dt"/>: ramps its weight by its weight rate (a
        /// fade-out reaching 0 empties the slot; a fade-in stops at 1), moves its time, writes Animation Events for live
        /// slots, and writes AnimationFinished when a once clip ends on a base slot.
        /// </summary>
        public void Advance(float dt, AssetStore assets, Entity player, MessageWriter events, MessageWriter finished)
        {
            for (var s = 0; s < Count; s++)
            {
                var clipHandle = Clip(s);
                if (clipHandle == 0u) continue;

                var rate = WeightRate(s);
                if (rate != 0f)
                {
                    var nextW = Weight(s) + rate * dt;
                    if (nextW <= 0f && rate <= 0f)
                    {
                        _w[_clip + s] = 0u;
                        _w[_time + s] = 0u;
                        _w[_weight + s] = 0u;
                        _w[_rate + s] = 0u;
                        continue;
                    }
                    if (nextW >= 1f && rate > 0f)
                    {
                        _w[_weight + s] = Word(1f);
                        _w[_rate + s] = 0u;
                    }
                    else
                    {
                        _w[_weight + s] = Word(nextW);
                    }
                }

                var clip = assets.GetData<AnimationClip>(clipHandle);
                if (clip is null) continue;
                var curT = Time(s);
                var nextT = AnimationPlugin.AdvanceClipSlot(
                    clip,
                    curT,
                    Speed(s),
                    dt,
                    Loops(s),
                    emitEvents: IsLive(s),
                    player,
                    clipHandle,
                    slot: (uint)s,
                    layer: _layer,
                    events,
                    out var justFinished);
                if (justFinished && _layer == 0u)
                    finished.Write(("player", player), ("slot", (uint)s));
                if (nextT != curT)
                    _w[_time + s] = Word(nextT);
            }
        }

        /// <summary>
        /// Rewrites all 4 slots from <paramref name="desired"/>: entries that are not live are dropped, entries for the same
        /// clip merge (weights add, speeds average by weight, the heavier entry's mode wins), at most 4 clips are kept, each
        /// keeps the time of the slot that held it unless <paramref name="resetTimes"/>, the rest are emptied, and weight
        /// rates are cleared.
        /// </summary>
        public void Reconcile(ReadOnlySpan<DesiredSlot> desired, bool resetTimes)
        {
            Span<uint> prevClips = stackalloc uint[Count];
            Span<float> prevTimes = stackalloc float[Count];
            for (var s = 0; s < Count; s++)
            {
                prevClips[s] = Clip(s);
                prevTimes[s] = Time(s);
            }

            Span<uint> clips = stackalloc uint[Count];
            Span<float> times = stackalloc float[Count];
            Span<float> speeds = [1f, 1f, 1f, 1f];
            Span<float> weights = stackalloc float[Count];
            Span<uint> modes = stackalloc uint[Count];

            var outCount = 0;
            for (var i = 0; i < desired.Length; i++)
            {
                var d = desired[i];
                if (!AnimationSlots.IsLive(d.ClipHandle, d.Weight)) continue;

                var existing = clips[..outCount].IndexOf(d.ClipHandle);
                if (existing >= 0)
                {
                    var prevW = weights[existing];
                    var newW = prevW + d.Weight;
                    speeds[existing] = newW > 0f ? (speeds[existing] * prevW + d.Speed * d.Weight) / newW : speeds[existing];
                    weights[existing] = newW;
                    if (d.Weight > prevW) modes[existing] = d.PlayerMode;
                    continue;
                }

                if (outCount >= Count) break;
                clips[outCount] = d.ClipHandle;
                speeds[outCount] = d.Speed;
                weights[outCount] = d.Weight;
                modes[outCount] = d.PlayerMode;
                var prevIdx = resetTimes ? -1 : prevClips.IndexOf(d.ClipHandle);
                times[outCount] = prevIdx >= 0 ? prevTimes[prevIdx] : 0f;
                outCount++;
            }

            for (var s = 0; s < Count; s++)
            {
                Set(s, clips[s], times[s], speeds[s], weights[s], modes[s]);
                SetRate(s, 0f);
            }
        }

        /// <summary>Starts <paramref name="clip"/> on <paramref name="slot"/> from time 0, with no weight ramp.</summary>
        public void Play(int slot, uint clip, string mode, float speed, float weight)
        {
            CheckSlot(slot);
            Set(slot, clip, 0f, speed, weight, ModeWord(mode));
            SetRate(slot, 0f);
        }

        /// <summary>
        /// Fades <paramref name="clip"/> in on the first empty slot (else the lightest one) over <paramref name="duration"/>
        /// seconds while every other occupied slot fades out; a duration of 0 or less swaps at once and empties the
        /// others. Returns the chosen slot.
        /// </summary>
        public int Crossfade(uint clip, float duration, string mode, float speed)
        {
            var modeWord = ModeWord(mode);
            var chosen = -1;
            for (var i = 0; i < Count; i++)
            {
                if (Clip(i) == 0u) { chosen = i; break; }
            }
            if (chosen < 0)
            {
                chosen = 0;
                for (var i = 1; i < Count; i++)
                {
                    if (Weight(i) < Weight(chosen)) chosen = i;
                }
            }

            var rate = duration > 0f ? 1f / duration : 0f;
            for (var i = 0; i < Count; i++)
            {
                if (i == chosen || Clip(i) == 0u) continue;
                if (duration <= 0f)
                {
                    _w[_clip + i] = 0u;
                    _w[_weight + i] = Word(0f);
                    SetRate(i, 0f);
                }
                else SetRate(i, -rate);
            }

            Set(chosen, clip, 0f, speed, duration <= 0f ? 1f : 0f, modeWord);
            SetRate(chosen, duration <= 0f ? 0f : rate);
            return chosen;
        }

        /// <summary>
        /// Where an assigned clip goes: the first empty slot, else slot 0. <paramref name="needsWeight"/> is true when that
        /// slot's weight is 0, so the assigned clip gets weight 1.
        /// </summary>
        public int AssignSlot(out bool needsWeight)
        {
            var slot = 0;
            for (var i = 0; i < Count; i++)
            {
                if (Clip(i) == 0u) { slot = i; break; }
            }
            needsWeight = Weight(slot) == 0f;
            return slot;
        }
    }

    /// <summary>The Animation Layers row: per-layer state machine state, weight and blend mode, and each layer's 4 slots.</summary>
    internal readonly ref struct LayerRow
    {
        private readonly Span<uint> _w;
        private readonly int _base;

        internal LayerRow(Span<uint> words, int rowBase)
        {
            _w = words;
            _base = rowBase;
        }

        public SlotGroup Slots(int layer) =>
            new(_w, _base, LayersLayout, layer * Count, (uint)(layer + 1), Weight(layer) > 0f);

        /// <summary>The layer weight sampling and events use (see <see cref="EffectiveLayerWeight"/>).</summary>
        public float Weight(int layer) => EffectiveLayerWeight(StoredWeight(layer));

        /// <summary>The layer weight as stored, which may be out of range or non-finite.</summary>
        public float StoredWeight(int layer) => Bits(_w[_base + LayerWeightOff + layer] ^ LayerWeightMask[layer]);

        public uint BlendMode(int layer) => _w[_base + BlendModeOff + layer];

        /// <summary>Stores <paramref name="weight"/> as given and <paramref name="blendMode"/> for <paramref name="layer"/>.</summary>
        public void SetWeight(int layer, float weight, uint blendMode)
        {
            _w[_base + LayerWeightOff + layer] = Word(weight) ^ LayerWeightMask[layer];
            _w[_base + BlendModeOff + layer] = blendMode;
        }

        public void ReadState(int layer, out int stateIndex, out int nextStateIndex, out float stateTime, out float transitionTime, out float transitionDuration)
        {
            stateIndex = unchecked((int)(_w[_base + StateIndexOff + layer] ^ StateIndexMask[layer]));
            nextStateIndex = unchecked((int)(_w[_base + NextStateIndexOff + layer] ^ NextStateIndexMask[layer]));
            stateTime = Bits(_w[_base + StateTimeOff + layer]);
            transitionTime = Bits(_w[_base + TransTimeOff + layer]);
            transitionDuration = Bits(_w[_base + TransDurOff + layer]);
        }

        public void WriteState(int layer, int stateIndex, int nextStateIndex, float stateTime, float transitionTime, float transitionDuration)
        {
            _w[_base + StateIndexOff + layer] = unchecked((uint)stateIndex) ^ StateIndexMask[layer];
            _w[_base + NextStateIndexOff + layer] = unchecked((uint)nextStateIndex) ^ NextStateIndexMask[layer];
            _w[_base + StateTimeOff + layer] = Word(stateTime);
            _w[_base + TransTimeOff + layer] = Word(transitionTime);
            _w[_base + TransDurOff + layer] = Word(transitionDuration);
        }

        /// <summary>Turns <paramref name="layer"/> off: no state, weight 0, and its slots' clip, time and weight cleared.</summary>
        public void Clear(int layer)
        {
            WriteState(layer, -1, -1, 0f, 0f, 0f);
            _w[_base + LayerWeightOff + layer] = Word(0f) ^ LayerWeightMask[layer];
            var slots = _base + layer * Count;
            for (var s = 0; s < Count; s++)
            {
                _w[slots + LayersLayout.Clip + s] = 0u;
                _w[slots + LayersLayout.Time + s] = 0u;
                _w[slots + LayersLayout.Weight + s] = 0u;
            }
        }

        /// <summary>
        /// Starts <paramref name="clip"/> on <paramref name="slot"/> of overlay <paramref name="layer"/> and sets the layer's
        /// weight (clamped to [0, 1]) and blend mode.
        /// </summary>
        public void Play(int layer, int slot, uint clip, string mode, float speed, float weight, float layerWeight, string blendMode)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(layer);
            ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(layer, AnimationComponents.MaxOverlayLayers);
            CheckSlot(slot);
            Span<uint> blend = stackalloc uint[1];
            BlendModeItem.Write(blend, 0, blendMode);
            Slots(layer).Play(slot, clip, mode, speed, weight);
            SetWeight(layer, Math.Clamp(layerWeight, 0f, 1f), blend[0]);
        }
    }
}
