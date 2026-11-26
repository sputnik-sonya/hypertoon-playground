using UnityEngine;

namespace Evets
{
    /// <summary>
    /// Light given off by one celestial body while it is the source of the directional light.
    /// </summary>
    [System.Serializable]
    public struct CelestialLight
    {
        [Tooltip("Color of the directional light while this body is the light source. " +
                 "For the sun, this is also the color of the sun disc in the sky (unless Customize Sun Color is on).")]
        public Color color;
        [Tooltip("Intensity of the directional light while this body is the light source and fully above the horizon.")]
        [Min(0)] public float intensity;

        public CelestialLight(Color color, float intensity)
        {
            this.color = color;
            this.intensity = intensity;
        }
    }

    [ExecuteAlways] // this script runs in edit mode to see changes to skybox live
    public class SkyboxController : MonoBehaviour
    {
        [Header("Settings")]
        [SerializeField] private SkyboxSettings skyboxSettings;

        [Header("References")]
        // !!! important, required for skybox to function as default
        // Celestial bodies in skybox follows the rotation of these transforms
        [SerializeField] private Transform sun;
        [SerializeField] private Transform moon;
        [SerializeField] private Transform moon1;
        [SerializeField] private Transform moon2;

        [Header("Main Light")]
        [SerializeField] private bool isMatchingDirectionalLightWithSun = true;
        [Tooltip("Your scene's directional light. It follows whichever body (sun or moon) currently gives the most light, " +
                 "and takes on that body's color and intensity below. " +
                 "One light is used on purpose: URP only gives the main light shadows, and HyperToon shades additional lights differently.")]
        [SerializeField] private Light directionalLight;
        [SerializeField] private CelestialLight sunLight = new CelestialLight(Color.white, 1f);
        [SerializeField] private CelestialLight moonLight = new CelestialLight(new Color(0.65f, 0.75f, 1f), 0.15f);
        [SerializeField] private CelestialLight moon1Light = new CelestialLight(new Color(0.65f, 0.75f, 1f), 0.15f);
        [SerializeField] private CelestialLight moon2Light = new CelestialLight(new Color(0.65f, 0.75f, 1f), 0.15f);
        [Tooltip("Scale each moon's light by how much of its face the sun lights: a full moon gives full light, a new moon none.")]
        [SerializeField] private bool scaleMoonLightByPhase = true;

        [Header("Horizon Fade (degrees above horizon)")]
        [Tooltip("A body gives no light at or below this elevation.")]
        [SerializeField] private float lightOffElevation = 0f;
        [Tooltip("A body gives full light at or above this elevation.")]
        [SerializeField] private float lightFullElevation = 10f;

        [Header("Light Handoff")]
        [Tooltip("Seconds the light takes to fade out and back in when it moves to a different body, " +
                 "so shadows never swing across the scene while lit. Handoffs are instant in edit mode.")]
        [SerializeField, Min(0)] private float handoffDuration = 1f;

        [Header("Sun Rotation")]
        [SerializeField] private bool isRotatingSun = true;
        [Tooltip("Day time in hours, used to calculate the rotation of the sun. " +
                 "The sun will rotate around the Y axis, while the moon will rotate around the Z axis.")]
        [SerializeField] private float dayTime = 16f; // 16 hours for a full rotation, default is 24 hours

        // A body must give this much more light than the current one to take over, so two bodies
        // with nearly equal light don't keep stealing the light from each other.
        private const float SwitchRatio = 1.1f;
        private const float OffThreshold = 0.001f;
        // Never go fully dark: without RenderSettings.sun set, URP drops a directional light at intensity 0
        // as the main light, which turns off main light shadows and resets the main light direction.
        private const float MinLightIntensity = 0.01f;
        private const int BodyCount = 4; // sun, moon, moon1, moon2

        private readonly Transform[] bodies = new Transform[BodyCount];
        private readonly CelestialLight[] bodyLights = new CelestialLight[BodyCount];
        private readonly float[] bodyIntensities = new float[BodyCount];
        private int activeBody = -1;
        private float handoff = 1f; // 0 = faded out for a handoff, 1 = fully on

        // shader values
        private static readonly int SunDir = Shader.PropertyToID("_SunDir");
        private static readonly int SunLightColor = Shader.PropertyToID("_SunLightColor");
        private static readonly int MoonDir = Shader.PropertyToID("_MoonDir");
        private static readonly int MoonSpaceMatrix = Shader.PropertyToID("_MoonSpaceMatrix");
        private static readonly int MoonDir1 = Shader.PropertyToID("_MoonDir1");
        private static readonly int MoonSpaceMatrix1 = Shader.PropertyToID("_MoonSpaceMatrix1");
        private static readonly int MoonDir2 = Shader.PropertyToID("_MoonDir2");
        private static readonly int MoonSpaceMatrix2 = Shader.PropertyToID("_MoonSpaceMatrix2");

        private void Update()
        {
            if (Application.isPlaying && isRotatingSun) RotateSun(360f, dayTime * 60f);
        }

        private void LateUpdate()
        {
            // update shader values for each celestial body following their respective transforms
            Shader.SetGlobalVector(SunDir, -sun.forward); // Sun
            SetMoonShaderValues(moon, MoonDir, MoonSpaceMatrix);
            SetMoonShaderValues(moon1, MoonDir1, MoonSpaceMatrix1);
            SetMoonShaderValues(moon2, MoonDir2, MoonSpaceMatrix2);

            // the sun disc takes the sun light's color, not the main light's, which can belong to a moon
            Color sunDiscColor = sunLight.color * CloudLightFactor();
            if (QualitySettings.activeColorSpace == ColorSpace.Linear) sunDiscColor = sunDiscColor.linear;
            Shader.SetGlobalVector(SunLightColor, sunDiscColor);

            // match directional light to the current dominant celestial body
            if (isMatchingDirectionalLightWithSun) MatchLighting();
        }

        private static void SetMoonShaderValues(Transform moonTransform, int dirId, int matrixId)
        {
            if (!moonTransform) return;
            Shader.SetGlobalVector(dirId, -moonTransform.forward);
            Shader.SetGlobalMatrix(matrixId, new Matrix4x4(-moonTransform.forward,
                -moonTransform.up, -moonTransform.right, Vector4.zero).transpose);
        }

        private void MatchLighting()
        {
            if (!directionalLight)
            {
                Debug.LogWarning("Remember to assign a directional light in the SkyboxController component to match the lighting with the skybox's visuals");
                return;
            }

            UpdateBodyIntensities();

            // the body currently giving the most light (ties go to the sun, then moons in order)
            int brightest = 0;
            for (int i = 1; i < BodyCount; i++)
                if (bodyIntensities[i] > bodyIntensities[brightest]) brightest = i;

            if (activeBody < 0 || !Application.isPlaying || handoffDuration <= 0f)
            {
                // edit mode has no meaningful frame time, so hand off instantly
                activeBody = brightest;
                handoff = 1f;
            }
            else
            {
                bool wantsSwitch = brightest != activeBody &&
                                   bodyIntensities[brightest] > bodyIntensities[activeBody] * SwitchRatio;
                // fading out and fading back in each take half of the handoff
                float step = Time.deltaTime * 2f / handoffDuration;

                if (wantsSwitch && bodyIntensities[activeBody] * handoff <= OffThreshold)
                {
                    // the light is already dark (the active body has set), so move it now and fade in
                    activeBody = brightest;
                    handoff = 0f;
                }
                else if (wantsSwitch)
                {
                    // fade out on the old body before moving, so shadows never swing across the scene while lit
                    handoff = Mathf.MoveTowards(handoff, 0f, step);
                }
                else
                {
                    handoff = Mathf.MoveTowards(handoff, 1f, step);
                }
            }

            // follow the body exactly; it already moves smoothly
            directionalLight.transform.rotation = bodies[activeBody].rotation;
            directionalLight.color = bodyLights[activeBody].color;
            directionalLight.intensity = Mathf.Max(MinLightIntensity,
                bodyIntensities[activeBody] * handoff * CloudLightFactor());
        }

        /// <summary>
        /// How much light each body gives right now: its intensity, faded across the horizon,
        /// and for moons scaled by phase. Bodies that are missing or turned off give none.
        /// </summary>
        private void UpdateBodyIntensities()
        {
            bodies[0] = sun; bodies[1] = moon; bodies[2] = moon1; bodies[3] = moon2;
            bodyLights[0] = sunLight; bodyLights[1] = moonLight; bodyLights[2] = moon1Light; bodyLights[3] = moon2Light;
            // only moons drawn by the skybox give light
            int moonCount = skyboxSettings ? skyboxSettings.MoonCount : BodyCount - 1;
            Vector3 sunDir = -sun.forward;

            for (int i = 0; i < BodyCount; i++)
            {
                bool isOn = bodies[i] && (i == 0 || i <= moonCount);
                if (!isOn)
                {
                    bodies[i] = sun; // a light still needs somewhere to point
                    bodyIntensities[i] = 0f;
                    continue;
                }

                Vector3 bodyDir = -bodies[i].forward; // direction from the scene towards the body
                float elevation = Mathf.Asin(Mathf.Clamp(bodyDir.y, -1f, 1f)) * Mathf.Rad2Deg;
                float horizonFade = lightFullElevation > lightOffElevation
                    ? Mathf.SmoothStep(0f, 1f, Mathf.InverseLerp(lightOffElevation, lightFullElevation, elevation))
                    : (elevation > lightOffElevation ? 1f : 0f);
                // fraction of the moon's face lit by the sun: 1 when opposite the sun (full), 0 when in front of it (new)
                float phase = i > 0 && scaleMoonLightByPhase ? (1f - Vector3.Dot(sunDir, bodyDir)) * 0.5f : 1f;

                bodyIntensities[i] = bodyLights[i].intensity * horizonFade * phase;
            }
        }

        /// <summary>
        /// Clouds dim the light (and the sun disc) as cloudiness goes up.
        /// </summary>
        private float CloudLightFactor()
        {
            return skyboxSettings ? Mathf.Lerp(1, .7f, skyboxSettings.cloudiness) : 1f;
        }

        private void RotateSun(float degree, float duration)
        {
            //sun rotation
            float sunRotateSpeed = degree / duration;
            sun.localRotation *= Quaternion.AngleAxis(sunRotateSpeed * Time.deltaTime, Vector3.right);
        }
    }
}
