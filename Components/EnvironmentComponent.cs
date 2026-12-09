using System;
using V12.Core.Core.Interfaces;
using V12.Core;
using V12.Core.UI;
using V12.Rendering;
namespace V12.Components
{
    public enum BackgroundMode { SolidColor, Skybox }

    /// <summary>
    /// Scene-wide environment settings attached to an element.
    /// Controls sky/background and ambient lighting hints.
    /// </summary>
    [ComponentEntry("LIGHTING", "Environment", SingleInstance = true, SortOrder = 4, Icon = "mountain-sun")]
    public class EnvironmentComponent : ComponentBase
    {
        private BackgroundMode _mode = BackgroundMode.SolidColor;
        private float _skyR = 0.5f, _skyG = 0.6f, _skyB = 0.8f;
        private float _ambientR = 0.2f, _ambientG = 0.2f, _ambientB = 0.25f;
        private float _ambientEnergy = 1f;
        private float _skyEnergy = 1f;
        private float _skyboxRotation;
        private string _skyboxPath = string.Empty;

        public override string Name => "Environment";
        public override string Description => "Scene environment (sky, ambient light)";

        public BackgroundMode Mode
        {
            get => _mode;
            set { if (_mode != value) { _mode = value; MarkDirty(); } }
        }

        public float SkyR { get => _skyR; set { if (Math.Abs(_skyR - value) > 0.0001f) { _skyR = Clamp01(value); MarkDirty(); } } }
        public float SkyG { get => _skyG; set { if (Math.Abs(_skyG - value) > 0.0001f) { _skyG = Clamp01(value); MarkDirty(); } } }
        public float SkyB { get => _skyB; set { if (Math.Abs(_skyB - value) > 0.0001f) { _skyB = Clamp01(value); MarkDirty(); } } }

        public float AmbientR { get => _ambientR; set { if (Math.Abs(_ambientR - value) > 0.0001f) { _ambientR = Clamp01(value); MarkDirty(); } } }
        public float AmbientG { get => _ambientG; set { if (Math.Abs(_ambientG - value) > 0.0001f) { _ambientG = Clamp01(value); MarkDirty(); } } }
        public float AmbientB { get => _ambientB; set { if (Math.Abs(_ambientB - value) > 0.0001f) { _ambientB = Clamp01(value); MarkDirty(); } } }

        public float AmbientEnergy { get => _ambientEnergy; set { if (Math.Abs(_ambientEnergy - value) > 0.0001f) { _ambientEnergy = MathF.Max(0f, value); MarkDirty(); } } }

        /// <summary>Optional path to a skybox resource (Panorama or CubeMap).</summary>
        public string SkyboxPath { get => _skyboxPath; set { if (_skyboxPath != value) { _skyboxPath = value ?? string.Empty; MarkDirty(); } } }

        /// <summary>Brightness of the sky. Only the skybox panorama and the solid
        /// sky colour scale with it; 1 = the image's own values. Hosts that bake
        /// no sky energy ignore it.</summary>
        public float SkyEnergy
        {
            get => _skyEnergy;
            set { if (Math.Abs(_skyEnergy - value) > 0.0001f) { _skyEnergy = MathF.Max(0f, value); MarkDirty(); } }
        }

        /// <summary>Yaw of the skybox panorama in degrees, rotating the image
        /// around the world's up axis. Use it to line a panorama's prettiest
        /// stretch up with the view the game opens on.</summary>
        public float SkyboxRotation
        {
            get => _skyboxRotation;
            set { if (Math.Abs(_skyboxRotation - value) > 0.0001f) { _skyboxRotation = value; MarkDirty(); } }
        }

        // ── Shadows ─────────────────────────────────────────────────────────

        private bool _shadowsEnabled = true;
        private float _shadowDistance = 100f;
        private float _shadowBias = 2f;
        private float _shadowNormalBias = 1f;
        private float _shadowOpacity = 1f;

        /// <summary>Master switch for realtime shadows from every light.</summary>
        public bool ShadowsEnabled
        {
            get => _shadowsEnabled;
            set { if (_shadowsEnabled != value) { _shadowsEnabled = value; MarkDirty(); } }
        }

        /// <summary>How far from the camera directional shadows are drawn. Smaller
        /// values spend the shadow map on the near scene and look sharper.</summary>
        public float ShadowDistance
        {
            get => _shadowDistance;
            set { if (Math.Abs(_shadowDistance - value) > 0.0001f) { _shadowDistance = MathF.Max(1f, value); MarkDirty(); } }
        }

        /// <summary>Depth offset used when comparing against the shadow map. Raise
        /// it when a large flat surface (a floor) shadows itself.</summary>
        public float ShadowBias
        {
            get => _shadowBias;
            set { if (Math.Abs(_shadowBias - value) > 0.0001f) { _shadowBias = MathF.Max(0f, value); MarkDirty(); } }
        }

        /// <summary>Extra offset along the surface normal, for grazing angles.</summary>
        public float ShadowNormalBias
        {
            get => _shadowNormalBias;
            set { if (Math.Abs(_shadowNormalBias - value) > 0.0001f) { _shadowNormalBias = MathF.Max(0f, value); MarkDirty(); } }
        }

        /// <summary>How dark a shadow is. 1 = fully occluded, 0 = no visible shadow.</summary>
        public float ShadowOpacity
        {
            get => _shadowOpacity;
            set { if (Math.Abs(_shadowOpacity - value) > 0.0001f) { _shadowOpacity = Clamp01(value); MarkDirty(); } }
        }

        // ── Fog ──────────────────────────────────────────────────────────────

        private FogMode _fogMode = FogMode.None;
        private float _fogR = 0.8f, _fogG = 0.8f, _fogB = 0.8f;
        private float _fogStart;
        private float _fogEnd = 100f;
        private float _fogDensity = 0.01f;
        private float _fogSkyAffect;
        private bool _volumetricFogEnabled;
        private float _volumetricFogDensity = 0.01f;
        private float _volumetricFogAnisotropy = 0.5f;
        private float _volumetricFogLength = 64f;
        private float _volumetricFogSkyAffect;

        /// <summary>
        /// Depth fog mode. Volumetric fog is controlled separately by
        /// <see cref="VolumetricFogEnabled"/>.
        /// </summary>
        public FogMode FogMode
        {
            get => _fogMode;
            set { if (_fogMode != value) { _fogMode = value; MarkDirty(); } }
        }

        public float FogR { get => _fogR; set { if (Math.Abs(_fogR - value) > 0.0001f) { _fogR = Clamp01(value); MarkDirty(); } } }
        public float FogG { get => _fogG; set { if (Math.Abs(_fogG - value) > 0.0001f) { _fogG = Clamp01(value); MarkDirty(); } } }
        public float FogB { get => _fogB; set { if (Math.Abs(_fogB - value) > 0.0001f) { _fogB = Clamp01(value); MarkDirty(); } } }

        /// <summary>Start distance for <see cref="FogMode.Linear"/>.</summary>
        public float FogStart { get => _fogStart; set { if (Math.Abs(_fogStart - value) > 0.0001f) { _fogStart = MathF.Max(0f, value); MarkDirty(); } } }

        /// <summary>End distance for <see cref="FogMode.Linear"/>.</summary>
        public float FogEnd { get => _fogEnd; set { if (Math.Abs(_fogEnd - value) > 0.0001f) { _fogEnd = MathF.Max(0f, value); MarkDirty(); } } }

        /// <summary>Depth-fog density. Exponential modes use this as their falloff constant.</summary>
        public float FogDensity { get => _fogDensity; set { if (Math.Abs(_fogDensity - value) > 0.0001f) { _fogDensity = MathF.Max(0f, value); MarkDirty(); } } }

        /// <summary>How much the sky is affected by depth fog, 0..1.</summary>
        public float FogSkyAffect { get => _fogSkyAffect; set { if (Math.Abs(_fogSkyAffect - value) > 0.0001f) { _fogSkyAffect = Clamp01(value); MarkDirty(); } } }

        /// <summary>Enables Godot (or another backend's) screen-space volumetric fog.</summary>
        public bool VolumetricFogEnabled
        {
            get => _volumetricFogEnabled;
            set { if (_volumetricFogEnabled != value) { _volumetricFogEnabled = value; MarkDirty(); } }
        }

        /// <summary>Volumetric fog scattering density.</summary>
        public float VolumetricFogDensity
        {
            get => _volumetricFogDensity;
            set { if (Math.Abs(_volumetricFogDensity - value) > 0.0001f) { _volumetricFogDensity = MathF.Max(0f, value); MarkDirty(); } }
        }

        /// <summary>Forward/backward scattering bias, -1..1. Positive values glow around lights.</summary>
        public float VolumetricFogAnisotropy
        {
            get => _volumetricFogAnisotropy;
            set { if (Math.Abs(_volumetricFogAnisotropy - value) > 0.0001f) { _volumetricFogAnisotropy = Math.Clamp(value, -1f, 1f); MarkDirty(); } }
        }

        /// <summary>Maximum world-space distance the volumetric fog raymarches.</summary>
        public float VolumetricFogLength
        {
            get => _volumetricFogLength;
            set { if (Math.Abs(_volumetricFogLength - value) > 0.0001f) { _volumetricFogLength = MathF.Max(0.01f, value); MarkDirty(); } }
        }

        /// <summary>How much sky light is injected into the volumetric fog, 0..1.</summary>
        public float VolumetricFogSkyAffect
        {
            get => _volumetricFogSkyAffect;
            set { if (Math.Abs(_volumetricFogSkyAffect - value) > 0.0001f) { _volumetricFogSkyAffect = Clamp01(value); MarkDirty(); } }
        }

        public EnvironmentComponent() { }

        public EnvironmentComponent(BackgroundMode mode, float skyR, float skyG, float skyB)
        {
            _mode = mode; _skyR = Clamp01(skyR); _skyG = Clamp01(skyG); _skyB = Clamp01(skyB);
        }
        /// <summary>Generate editable environment fields for the inspector.</summary>
        public override void BuildInspector(IInspector inspector)
        {
            inspector.Section("Environment");
            inspector.Enum("Mode", () => Mode, v => Mode = v);
            inspector.Float("Sky Red", () => SkyR, v => SkyR = v);
            inspector.Float("Sky Green", () => SkyG, v => SkyG = v);
            inspector.Float("Sky Blue", () => SkyB, v => SkyB = v);
            inspector.Float("Ambient Red", () => AmbientR, v => AmbientR = v);
            inspector.Float("Ambient Green", () => AmbientG, v => AmbientG = v);
            inspector.Float("Ambient Blue", () => AmbientB, v => AmbientB = v);
            inspector.Float("Ambient Energy", () => AmbientEnergy, v => AmbientEnergy = v);
            inspector.String("Skybox Path", () => SkyboxPath, v => SkyboxPath = v);
            inspector.Float("Sky Energy", () => SkyEnergy, v => SkyEnergy = v);
            inspector.Float("Skybox Rotation", () => SkyboxRotation, v => SkyboxRotation = v);
            inspector.Section("Shadows");
            inspector.Bool("Enabled", () => ShadowsEnabled, v => ShadowsEnabled = v);
            inspector.Float("Distance", () => ShadowDistance, v => ShadowDistance = v);
            inspector.Float("Bias", () => ShadowBias, v => ShadowBias = v);
            inspector.Float("Normal Bias", () => ShadowNormalBias, v => ShadowNormalBias = v);
            inspector.Float("Opacity", () => ShadowOpacity, v => ShadowOpacity = v);
            inspector.Section("Fog");
            inspector.Enum("Mode", () => FogMode, v => FogMode = v);
            inspector.Float("Fog Red", () => FogR, v => FogR = v);
            inspector.Float("Fog Green", () => FogG, v => FogG = v);
            inspector.Float("Fog Blue", () => FogB, v => FogB = v);
            inspector.Float("Start", () => FogStart, v => FogStart = v);
            inspector.Float("End", () => FogEnd, v => FogEnd = v);
            inspector.Float("Density", () => FogDensity, v => FogDensity = v);
            inspector.Float("Sky Affect", () => FogSkyAffect, v => FogSkyAffect = v);
            inspector.Section("Volumetric Fog");
            inspector.Bool("Enabled", () => VolumetricFogEnabled, v => VolumetricFogEnabled = v);
            inspector.Float("Density", () => VolumetricFogDensity, v => VolumetricFogDensity = v);
            inspector.Float("Anisotropy", () => VolumetricFogAnisotropy, v => VolumetricFogAnisotropy = v);
            inspector.Float("Length", () => VolumetricFogLength, v => VolumetricFogLength = v);
            inspector.Float("Sky Affect", () => VolumetricFogSkyAffect, v => VolumetricFogSkyAffect = v);
        }

        public override IWorldElement BuildUI()
        {
            return new Element();
        }
        private static float Clamp01(float v) => Math.Max(0f, Math.Min(1f, v));
    }
}
