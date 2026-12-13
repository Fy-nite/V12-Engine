using System;
using System.Numerics;
using V12.Core;
using V12.Core.Core.Interfaces;
using V12.Core.Input;
using V12.Core.UI;

namespace V12.Components;

/// <summary>
/// Reads the pointer snapshot and exposes pen-tablet state with a tunable
/// pressure response. Input itself stays host-owned; this component only
/// smooths and maps the raw pressure for gameplay (brush size, stroke alpha,
/// trigger strength).
/// <para>
/// A mouse or touch reports pressure 1, so the same code path works without a
/// tablet. A pen hovering above the surface reports 0; touching down reports
/// its real pressure. If a driver reports pressure 0 while the tip is down, the
/// component falls back to 1 so a click still draws.
/// </para>
/// </summary>
[ComponentEntry("INPUT", "Pen Input", SingleInstance = true, SortOrder = 1, Icon = "pen-tool")]
public sealed class PenInputComponent : ComponentBase
{
    private InputService? _input;
    private float _pressure = 1f;
    private bool _loggedPen;

    /// <summary>Use the tablet's pressure. Off reports 1 for every device.</summary>
    public bool UsePenPressure { get; set; } = true;

    /// <summary>Raw pressure mapped to 0.</summary>
    public float PressureMin { get; set; } = 0f;

    /// <summary>Raw pressure mapped to 1.</summary>
    public float PressureMax { get; set; } = 1f;

    /// <summary>Gamma after the min/max remap. Below 1 is softer, above 1 is firmer.</summary>
    public float PressureExponent { get; set; } = 1f;

    /// <summary>Raw pressure below this reads as 0.</summary>
    public float DeadZone { get; set; } = 0.01f;

    /// <summary>0 is instant, 1 is very laggy. Smoothing is frame-rate independent.</summary>
    public float Smoothing { get; set; } = 0.25f;

    public override string Name => "Pen Input";
    public override string Description => "Pen pressure, tilt and eraser state with a pressure curve";

    /// <summary>Pressure after the curve and smoothing, 0..1.</summary>
    public float Pressure => _pressure;

    public float RawPressure { get; private set; }
    public Vector2 Tilt { get; private set; }
    public Vector2 Pointer { get; private set; }
    public Vector2 PointerNormalized { get; private set; }

    public bool IsPen { get; private set; }
    public bool IsTouch { get; private set; }
    public bool IsInverted { get; private set; }
    public bool TipDown { get; private set; }
    public bool BarrelDown { get; private set; }

    public override void OnAttach(IWorldElement element)
    {
        base.OnAttach(element);
        _input = GameRoot.Instance?.Registry.Get<InputService>();
    }

    public override void OnDetach(IWorldElement element)
    {
        _input = null;
        base.OnDetach(element);
    }

    public override void Update(float deltaTime)
    {
        _input ??= GameRoot.Instance?.Registry.Get<InputService>();
        if (_input is null)
            return;

        InputSnapshot snapshot = _input.GetSnapshot();
        Pointer = snapshot.MousePosition;
        PointerNormalized = snapshot.PointerNormalized;
        Tilt = snapshot.PointerTilt;
        IsPen = snapshot.PointerKind == InputPointerKind.Pen;
        IsTouch = snapshot.PointerKind == InputPointerKind.Touch;
        IsInverted = snapshot.PenInverted;
        TipDown = snapshot.LeftDown;
        BarrelDown = snapshot.RightDown;

        if (IsPen && !_loggedPen)
        {
            _loggedPen = true;
            GameRoot.Log.Information(
                "[PenInput] Pen tablet detected (pressure {Pressure:0.###}).", snapshot.PointerPressure);
        }

        float raw = snapshot.PointerPressure;
        if (!IsPen || !UsePenPressure)
        {
            raw = 1f;
        }
        else if (TipDown && raw <= 0.001f)
        {
            // Some drivers send a click without a pressure sample on the same
            // event. Treat the tip as full pressure rather than drawing nothing.
            raw = 1f;
        }

        RawPressure = Math.Clamp(raw, 0f, 1f);
        float target = ApplyCurve(RawPressure);
        _pressure = Smooth(_pressure, target, deltaTime);
    }

    private float ApplyCurve(float raw)
    {
        float min = Math.Clamp(PressureMin, 0f, 1f);
        float max = Math.Clamp(PressureMax, 0f, 1f);
        if (max <= min + 1e-4f)
            return raw > min ? 1f : 0f;

        float value = Math.Clamp((raw - min) / (max - min), 0f, 1f);
        float dead = Math.Clamp(DeadZone, 0f, 0.95f);
        if (value <= dead)
            return 0f;

        value = (value - dead) / (1f - dead);
        float exponent = Math.Clamp(PressureExponent, 0.1f, 4f);
        return MathF.Pow(value, exponent);
    }

    private float Smooth(float current, float target, float deltaTime)
    {
        if (!IsPen || Smoothing <= 0.001f || deltaTime <= 0f)
            return target;

        // Half a second of smoothing at 1, nearly instant at 0.
        float tau = MathF.Max(0.005f, Math.Clamp(Smoothing, 0f, 1f) * 0.5f);
        float alpha = 1f - MathF.Exp(-deltaTime / tau);
        return current + (target - current) * alpha;
    }

    public override void BuildInspector(IInspector inspector)
    {
        inspector.Section("Pen Input");
        inspector.Bool("Use Pen Pressure", () => UsePenPressure, v => UsePenPressure = v);
        inspector.Float("Pressure Min", () => PressureMin, v => PressureMin = v);
        inspector.Float("Pressure Max", () => PressureMax, v => PressureMax = v);
        inspector.Float("Pressure Exponent", () => PressureExponent, v => PressureExponent = v);
        inspector.Float("Dead Zone", () => DeadZone, v => DeadZone = v);
        inspector.Float("Smoothing", () => Smoothing, v => Smoothing = v);
        inspector.ReadOnly("Device", IsPen ? (IsInverted ? "pen (eraser)" : "pen") : IsTouch ? "touch" : "mouse");
        inspector.ReadOnly("Raw Pressure", RawPressure.ToString("0.###"));
        inspector.ReadOnly("Pressure", _pressure.ToString("0.###"));
        inspector.ReadOnly("Tip", TipDown ? "down" : "up");
        inspector.ReadOnly("Barrel", BarrelDown ? "down" : "up");
    }
}
