using Beutl.Graphics3D.Nodes;

namespace Beutl.Graphics3D.Lighting;

internal static class LightingShaderSource
{
    public static string LightTypes => $$"""
        const int MAX_LIGHTS = {{RenderContext3D.MaxLights}};
        const int LIGHT_DIRECTIONAL = 0;
        const int LIGHT_POINT = 1;
        const int LIGHT_SPOT = 2;
        """;

    public const string LightStruct = """
        struct Light {
            vec3 positionOrDirection;
            int type;
            vec3 color;
            float intensity;
            vec3 direction;
            float range;
            float constantAtt;
            float linearAtt;
            float quadraticAtt;
            float innerCutoff;
            float outerCutoff;
            int shadowIndex;
            // Padding to 80 bytes (multiple of 16 for std140 array alignment)
            int _pad1;
            int _pad2;
        };
        """;

    public const string LightFunctions = """
        float calculateAttenuation(float distance, float constant, float linear, float quadratic) {
            return 1.0 / (constant + linear * distance + quadratic * distance * distance);
        }

        struct LightSample {
            vec3 direction;
            vec3 radiance;
        };

        LightSample sampleLight(Light light, vec3 worldPos) {
            if (light.type == LIGHT_DIRECTIONAL) {
                return LightSample(normalize(-light.positionOrDirection), light.color * light.intensity);
            }

            vec3 lightToFrag = light.positionOrDirection - worldPos;
            float distance = length(lightToFrag);
            if (distance > light.range) {
                return LightSample(vec3(0.0), vec3(0.0));
            }

            vec3 L = normalize(lightToFrag);
            float attenuation = calculateAttenuation(
                distance, light.constantAtt, light.linearAtt, light.quadraticAtt);
            float spotEffect = 1.0;
            if (light.type == LIGHT_SPOT) {
                float theta = dot(L, normalize(-light.direction));
                float epsilon = light.innerCutoff - light.outerCutoff;
                // An inner cone as wide as the outer one or wider gives a hard edge at the outer cone,
                // which the shadow covers too.
                spotEffect = epsilon > 0.0
                    ? clamp((theta - light.outerCutoff) / epsilon, 0.0, 1.0)
                    : (theta > light.outerCutoff ? 1.0 : 0.0);
                if (spotEffect <= 0.0) {
                    return LightSample(vec3(0.0), vec3(0.0));
                }
            }

            return LightSample(L, light.color * light.intensity * attenuation * spotEffect);
        }
        """;

    public static string EnvironmentFunctions => $$"""
        const int ROUGHNESS_LEVELS = {{EnvironmentLightingPass.RoughnessLevels}};

        vec2 environmentBrdf(float roughness, float NdotV) {
            const vec4 c0 = vec4(-1.0, -0.0275, -0.572, 0.022);
            const vec4 c1 = vec4(1.0, 0.0425, 1.04, -0.04);
            vec4 r = roughness * c0 + c1;
            float a004 = min(r.x * r.x, exp2(-9.28 * NdotV)) * r.x + r.y;
            return vec2(-1.04, 1.04) * a004 + r.zw;
        }

        vec4 sampleEnvironmentIrradiance(samplerCube irradianceMap, vec3 normal) {
            return textureLod(irradianceMap, normal, 0.0);
        }

        vec3 sampleEnvironmentReflection(
            samplerCubeArray prefilteredMap, vec3 viewDirection, vec3 normal, float roughness) {
            vec3 reflected = reflect(-viewDirection, normal);
            float level = roughness * float(ROUGHNESS_LEVELS - 1);
            float lower = floor(level);
            float upper = min(lower + 1.0, float(ROUGHNESS_LEVELS - 1));
            return mix(textureLod(prefilteredMap, vec4(reflected, lower), 0.0).rgb,
                       textureLod(prefilteredMap, vec4(reflected, upper), 0.0).rgb, level - lower);
        }
        """;
}
