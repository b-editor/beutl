using System.Runtime.InteropServices;

namespace Beutl.Graphics3D.Lighting;

/// <summary>
/// Shader-compatible buffer of the scene lights (16-byte header, then 8 lights of 80 bytes).
/// </summary>
[StructLayout(LayoutKind.Sequential)]
internal struct LightsBufferData
{
    public int LightCount;
    private int _pad1;
    private int _pad2;
    private int _pad3;
    private LightData _light0;
    private LightData _light1;
    private LightData _light2;
    private LightData _light3;
    private LightData _light4;
    private LightData _light5;
    private LightData _light6;
    private LightData _light7;

    public void SetLight(int index, LightData light)
    {
        switch (index)
        {
            case 0:
                _light0 = light;
                break;
            case 1:
                _light1 = light;
                break;
            case 2:
                _light2 = light;
                break;
            case 3:
                _light3 = light;
                break;
            case 4:
                _light4 = light;
                break;
            case 5:
                _light5 = light;
                break;
            case 6:
                _light6 = light;
                break;
            case 7:
                _light7 = light;
                break;
        }
    }

    public static LightsBufferData FromLights(IReadOnlyList<LightData> lights)
    {
        var data = new LightsBufferData { LightCount = lights.Count };
        int count = Math.Min(lights.Count, RenderContext3D.MaxLights);
        for (int i = 0; i < count; i++)
            data.SetLight(i, lights[i]);
        return data;
    }
}
