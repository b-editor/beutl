using System.Text.Json.Nodes;
using Beutl.Composition;
using Beutl.NodeGraph;
using Beutl.NodeGraph.Composition;
using Beutl.NodeGraph.Nodes;
using Beutl.Serialization;

namespace Beutl.UnitTests.NodeGraph;

public class SavedAiNodeCompatibilityTests
{
    // Written by the AI nodes of an earlier Beutl: a prompt feeding an image generation that also takes an image source
    // as a reference and feeds the output, beside one image edit, video generation and video edit node.
    private const string SavedGraph = """
        {
          "Nodes": [
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "dfd96bc1-3649-48a9-a082-a62bc539decd",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "40,60",
              "Items": [
                {"IsEnabled": true, "Id": "d298d142-a8ef-438a-83b1-19b10f714233", "Name": "Output", "Animations": {}, "Expressions": {}, "Connections": ["789b0e4f-836c-4749-bf32-1376bb917d85"], "$type": "[Beutl.NodeGraph]:OutputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "0b4a4ad2-75f4-4d1e-8c60-edc82441490d", "Name": "Prompt", "Animations": {}, "Expressions": {}, "Setter": "a lighthouse at dusk", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "2a8487e2-40ec-4a25-bfb5-106e0a361d8c", "Name": "Style", "Animations": {}, "Expressions": {}, "Setter": "oil painting", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "ca4d4a96-ad69-474c-a985-da4256571aa7", "Name": "Composition", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "ccb42675-e078-462a-92de-477560ee436f", "Name": "Motion", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "76208334-125d-4ae2-a4e9-f4a807198a5a", "Name": "Exclusions", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"}
              ],
              "$type": "[Beutl.NodeGraph].Nodes.Generative:AiPromptNode"
            },
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "46912ad6-c1f3-48f8-b8df-2ab05b79dc4c",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "320,60",
              "Items": [
                {"IsEnabled": true, "Id": "9e382dae-94e6-4c13-a2d5-cc2fad6d74a4", "Name": "Image", "Animations": {}, "Expressions": {}, "Connections": ["ccbde094-59d4-47db-9a39-38f41f044548"], "$type": "[Beutl.NodeGraph]:OutputPort<[Beutl.Engine]Beutl.Graphics.Rendering:ImageSourceRenderNode>"},
                {"Connection": "789b0e4f-836c-4749-bf32-1376bb917d85", "IsEnabled": true, "Id": "be9f07f0-0780-42b7-9db7-13e4b93a18ac", "Name": "Prompt", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "0493397e-7674-4ca9-98e8-84354cb65668", "Name": "AspectRatio", "Animations": {}, "Expressions": {}, "Setter": "16:9", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "10deee9e-bf1b-4aa3-aa8e-87768e7aa588", "Name": "Model", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "790b8e91-0f5a-4042-89bf-3db6a45bfb79", "Name": "Background", "Animations": {}, "Expressions": {}, "Setter": "auto", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "ae8c3ba2-9279-42d5-b7c1-99f3f3163617", "Name": "Seed", "Animations": {}, "Expressions": {}, "Setter": 1234, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:Int32>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "6a5b01ab-338e-45ae-be55-3ad0e4953a1e", "Name": "SeedControl", "Animations": {}, "Expressions": {}, "Setter": 0, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Nodes.Generative:GenerativeSeedControl>"},
                {"IsEnabled": true, "Id": "9a41f43d-7ca1-4124-ac3b-7bb0bf14c4e5", "Name": "References", "Animations": {}, "Expressions": {}, "Connections": ["898be69d-9050-4d09-bc89-d997e82bc839"], "$type": "[Beutl.NodeGraph]:ListInputPort<[Beutl.Engine]Beutl.Graphics.Rendering:RenderNode>"},
                {"IsEnabled": true, "Id": "f20638a3-6665-4afc-8a86-baf95b1653ff", "Name": "GenerationPreview", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[Beutl.Engine]Beutl.Media.Source:Ref<[Beutl.Engine]Beutl.Media:Bitmap>>"},
                {"IsEnabled": true, "Id": "151b9384-fbc1-4295-89b3-25b3d518ab86", "Name": "GenerationStatus", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[System.Private.CoreLib]System:String>"}
              ],
              "RequestKeySeed": "146557cf6aee49a8b9caa7dc9de02e07",
              "Generations": [
                {"Image": "file:///beutl-fixture/resources/ai/lighthouse.png", "Video": null, "Fingerprint": "fingerprint", "ParameterFingerprint": "parameters", "ModelId": "model", "Seed": 7, "Summary": "kept result", "CreatedAt": "2026-01-02T03:04:05+00:00", "IsPinned": true, "Id": "8d27674d-8059-4e20-a2bd-b67b23d82b12", "Name": ""}
              ],
              "ActiveGenerationId": "8d27674d-8059-4e20-a2bd-b67b23d82b12",
              "$type": "[Beutl.NodeGraph].Nodes.Generative:AiImageGenerationNode"
            },
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "cc4777c3-cf48-4b72-bc83-b996a154e690",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "640,60",
              "Items": [
                {"Connection": "ccbde094-59d4-47db-9a39-38f41f044548", "IsEnabled": true, "Id": "b9215729-be92-4c88-80a4-0bde12f450a1", "Name": "Output", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:Object>"}
              ],
              "$type": "[Beutl.NodeGraph].Nodes:OutputNode"
            },
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "7ced7ecc-5d2d-42ca-877f-9e152ce90c67",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "40,320",
              "Items": [
                {"IsEnabled": true, "Id": "cbdd6d32-6fe9-4686-826d-57b9901b1937", "Name": "Output", "Animations": {}, "Expressions": {}, "Connections": ["898be69d-9050-4d09-bc89-d997e82bc839"], "$type": "[Beutl.NodeGraph]:OutputPort<[Beutl.Engine]Beutl.Graphics.Rendering:ImageSourceRenderNode>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "790b63a5-c4ae-4dee-9694-c4c4bf51e474", "Name": "Source", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.Engine]Beutl.Media.Source:ImageSource>"}
              ],
              "$type": "[Beutl.NodeGraph].Nodes:ImageSourceNode"
            },
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "712fe59e-efe3-4dd2-8c00-ff50492caf16",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "320,320",
              "Items": [
                {"IsEnabled": true, "Id": "29843120-9f9c-421b-96e3-e71ea7bafbcd", "Name": "Image", "Animations": {}, "Expressions": {}, "Connections": [], "$type": "[Beutl.NodeGraph]:OutputPort<[Beutl.Engine]Beutl.Graphics.Rendering:ImageSourceRenderNode>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "2debce03-e0eb-41ba-9cae-2dbba7e36812", "Name": "Source", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.Engine]Beutl.Graphics.Rendering:RenderNode>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "c6eace97-ff73-4e9b-9d87-e26ba43ce4fd", "Name": "Task", "Animations": {}, "Expressions": {}, "Setter": 0, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Generative:AiImageEditTask>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "7d4582f7-b287-420f-82ab-bc79ee00e28a", "Name": "Model", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "3ba58d7d-643d-43ce-b7f2-08a2d7a217ca", "Name": "Prompt", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "ffd1f679-4704-4909-9234-bc6e0173aff9", "Name": "OutpaintExpansion", "Animations": {}, "Expressions": {}, "Setter": 1, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Generative:AiOutpaintExpansion>"},
                {"IsEnabled": true, "Id": "325b3fb3-1167-4533-bfa1-b19027928b54", "Name": "GenerationPreview", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[Beutl.Engine]Beutl.Media.Source:Ref<[Beutl.Engine]Beutl.Media:Bitmap>>"},
                {"IsEnabled": true, "Id": "c67f533a-4c67-4e57-b9c5-8ea5d6f90336", "Name": "GenerationStatus", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[System.Private.CoreLib]System:String>"}
              ],
              "RequestKeySeed": "5ebfbb114f5041d69031f05df6748af3",
              "$type": "[Beutl.NodeGraph].Nodes.Generative:AiImageEditNode"
            },
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "1685d967-f087-47f7-a916-0204bdd49167",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "320,560",
              "Items": [
                {"IsEnabled": true, "Id": "0ddda440-0bb7-4a6f-a3a3-3f2725162c27", "Name": "Video", "Animations": {}, "Expressions": {}, "Connections": [], "$type": "[Beutl.NodeGraph]:OutputPort<[Beutl.Engine]Beutl.Media.Source:VideoSource>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "84e695bf-b6e8-4163-9284-58a14197f924", "Name": "Prompt", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "0db4f7c5-74dd-40fe-b660-f193748f4ee5", "Name": "Model", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "9977fbf0-37b5-437b-8f17-3b36836b3d7b", "Name": "Duration", "Animations": {}, "Expressions": {}, "Setter": 6, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:Int32>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "42788be6-9ecc-4f26-b912-84cad750672a", "Name": "Resolution", "Animations": {}, "Expressions": {}, "Setter": "720p", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "68eb32dd-51f2-4bdb-b77d-3f6547b3cf20", "Name": "AspectRatio", "Animations": {}, "Expressions": {}, "Setter": "16:9", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "963aeffe-b5b1-40f5-b913-856ff8f2500e", "Name": "GenerateAudio", "Animations": {}, "Expressions": {}, "Setter": true, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:Boolean>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "9b5e3a36-5e5e-4bb3-bdda-4d0d17256125", "Name": "Seed", "Animations": {}, "Expressions": {}, "Setter": 1428083693, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:Int32>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "8b18a923-cc99-4c58-b451-34013ef65dad", "Name": "SeedControl", "Animations": {}, "Expressions": {}, "Setter": 0, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Nodes.Generative:GenerativeSeedControl>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "05f6eb0c-a7a4-41d0-9603-486a3a987b5f", "Name": "FirstFrame", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.Engine]Beutl.Graphics.Rendering:RenderNode>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "8b98941a-f67c-41e2-8023-8387ae8060ff", "Name": "LastFrame", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.Engine]Beutl.Graphics.Rendering:RenderNode>"},
                {"IsEnabled": true, "Id": "0e69a4ba-29a7-4885-b6d2-1fe7b8326e22", "Name": "ImageReferences", "Animations": {}, "Expressions": {}, "Connections": [], "$type": "[Beutl.NodeGraph]:ListInputPort<[Beutl.Engine]Beutl.Graphics.Rendering:RenderNode>"},
                {"IsEnabled": true, "Id": "21ff04fd-0bdd-4c93-912f-da5b5c11f58f", "Name": "VideoReferences", "Animations": {}, "Expressions": {}, "Connections": [], "$type": "[Beutl.NodeGraph]:ListInputPort<[Beutl.Engine]Beutl.Media.Source:VideoSource>"},
                {"IsEnabled": true, "Id": "bcaeecbb-bd15-49af-a408-ce3e8f1d8d82", "Name": "GenerationPreview", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[Beutl.Engine]Beutl.Media.Source:Ref<[Beutl.Engine]Beutl.Media:Bitmap>>"},
                {"IsEnabled": true, "Id": "8b627136-0a65-4ece-b94f-0b3579db8782", "Name": "GenerationStatus", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[System.Private.CoreLib]System:String>"}
              ],
              "RequestKeySeed": "46bcdf894fb6401591781c96805e7995",
              "$type": "[Beutl.NodeGraph].Nodes.Generative:AiVideoGenerationNode"
            },
            {
              "IsExpanded": true,
              "EditorSize": {},
              "IsEnabled": true,
              "Id": "69b24976-9759-4cc3-bf68-e0c231882919",
              "Name": "",
              "Animations": {},
              "Expressions": {},
              "Position": "320,800",
              "Items": [
                {"IsEnabled": true, "Id": "2df1aa48-19d1-4582-9bc4-8369576a3e04", "Name": "Video", "Animations": {}, "Expressions": {}, "Connections": [], "$type": "[Beutl.NodeGraph]:OutputPort<[Beutl.Engine]Beutl.Media.Source:VideoSource>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "71235b85-d042-4b8b-8ea8-8d64c70ba4be", "Name": "Task", "Animations": {}, "Expressions": {}, "Setter": 0, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Generative:AiVideoEditMode>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "860d76fa-fa9e-4ae7-ac40-a520f42a5853", "Name": "Source", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.Engine]Beutl.Media.Source:VideoSource>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "023e7656-33eb-460a-b3b8-6d23fd52f4cd", "Name": "Model", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "460b84a2-2f03-429c-b0bb-9b13f05a0811", "Name": "Prompt", "Animations": {}, "Expressions": {}, "Setter": "", "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:String>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "a2d62c15-188c-44c7-a9e3-1536944ed51b", "Name": "Duration", "Animations": {}, "Expressions": {}, "Setter": 6, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[System.Private.CoreLib]System:Int32>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "5200b843-c36c-4947-af4c-47bcdac9e270", "Name": "CharacterImage", "Animations": {}, "Expressions": {}, "Setter": null, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.Engine]Beutl.Graphics.Rendering:RenderNode>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "2ac4ee45-3b1e-4807-936b-e606adaedacf", "Name": "Orientation", "Animations": {}, "Expressions": {}, "Setter": 0, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Generative:AiMotionOrientation>"},
                {"Connection": "00000000-0000-0000-0000-000000000000", "IsEnabled": true, "Id": "332aebb2-fbd9-4b73-bfb8-b39fc8739575", "Name": "Quality", "Animations": {}, "Expressions": {}, "Setter": 0, "$type": "[Beutl.NodeGraph]:DefaultInputPort<[Beutl.NodeGraph].Generative:AiMotionQuality>"},
                {"IsEnabled": true, "Id": "8897ba1b-9050-4ecc-964d-f16ff7c4a0b7", "Name": "GenerationPreview", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[Beutl.Engine]Beutl.Media.Source:Ref<[Beutl.Engine]Beutl.Media:Bitmap>>"},
                {"IsEnabled": true, "Id": "de8c20cd-5e71-4a66-97df-2aeeb533ad4b", "Name": "GenerationStatus", "Animations": {}, "Expressions": {}, "$type": "[Beutl.NodeGraph]:NodeMonitor<[System.Private.CoreLib]System:String>"}
              ],
              "RequestKeySeed": "97fd51321d5f4daab36f377cbd474c95",
              "$type": "[Beutl.NodeGraph].Nodes.Generative:AiVideoEditNode"
            }
          ],
          "AllConnections": [
            {"Input": "be9f07f0-0780-42b7-9db7-13e4b93a18ac", "Output": "d298d142-a8ef-438a-83b1-19b10f714233", "Status": 6, "Id": "789b0e4f-836c-4749-bf32-1376bb917d85", "Name": ""},
            {"Input": "9a41f43d-7ca1-4124-ac3b-7bb0bf14c4e5", "Output": "cbdd6d32-6fe9-4686-826d-57b9901b1937", "Status": 6, "Id": "898be69d-9050-4d09-bc89-d997e82bc839", "Name": ""},
            {"Input": "b9215729-be92-4c88-80a4-0bde12f450a1", "Output": "9e382dae-94e6-4c13-a2d5-cc2fad6d74a4", "Status": 6, "Id": "ccbde094-59d4-47db-9a39-38f41f044548", "Name": ""}
          ],
          "IsEnabled": true,
          "Id": "605b4c0b-e1b8-4faf-832e-3cba165cdb68",
          "Name": "",
          "Animations": {},
          "Expressions": {},
          "$type": "[Beutl.NodeGraph]:GraphModel"
        }
        """;

    private static readonly string[] s_aiNodeTypes =
    [
        "[Beutl.NodeGraph].Nodes.Generative:AiPromptNode",
        "[Beutl.NodeGraph].Nodes.Generative:AiImageGenerationNode",
        "[Beutl.NodeGraph].Nodes.Generative:AiImageEditNode",
        "[Beutl.NodeGraph].Nodes.Generative:AiVideoGenerationNode",
        "[Beutl.NodeGraph].Nodes.Generative:AiVideoEditNode",
    ];

    [Test]
    public void AGraphSavedWithAiNodesKeepsThemAndTheirConnectionsAcrossSaves()
    {
        JsonObject saved = JsonNode.Parse(SavedGraph)!.AsObject();

        GraphModel graph = Load(saved.DeepClone().AsObject());
        JsonObject written = CoreSerializer.SerializeToJsonObject(graph);
        GraphModel reloaded = Load(written.DeepClone().AsObject());
        JsonObject rewritten = CoreSerializer.SerializeToJsonObject(reloaded);

        JsonArray savedNodes = saved["Nodes"]!.AsArray();
        foreach (GraphModel model in (GraphModel[])[graph, reloaded])
        {
            string[] unavailable =
            [
                .. model
                    .Nodes.OfType<FallbackGraphNode>()
                    .Select(node =>
                        savedNodes.Single(json => (Guid)json!["Id"]! == node.Id.Value)!["$type"]!.GetValue<string>()
                    ),
            ];

            using (Assert.EnterMultipleScope())
            {
                Assert.That(unavailable, Is.EquivalentTo(s_aiNodeTypes));
                Assert.That(model.Nodes.OfType<OutputNode>().Count(), Is.EqualTo(1));
                Assert.That(model.Nodes.OfType<ImageSourceNode>().Count(), Is.EqualTo(1));
                Assert.That(Endpoints(model), Is.EquivalentTo(Endpoints(saved)));
            }

            using var snapshot = new GraphSnapshot();
            snapshot.Build(model, CompositionContext.Default);
            Assert.DoesNotThrow(() => snapshot.Evaluate(CompositionContext.Default));
        }

        foreach (JsonObject json in (JsonObject[])[written, rewritten])
        {
            foreach (string type in s_aiNodeTypes)
            {
                Assert.That(
                    JsonNode.DeepEquals(NodeOfType(json, type), NodeOfType(saved, type)),
                    Is.True,
                    $"{type} was not written back as it was saved."
                );
            }

            Assert.That(
                JsonNode.DeepEquals(json["AllConnections"], saved["AllConnections"]),
                Is.True,
                json["AllConnections"]!.ToJsonString()
            );
        }
    }

    private static GraphModel Load(JsonObject json) =>
        (GraphModel)CoreSerializer.DeserializeFromJsonObject(json, typeof(GraphModel));

    private static JsonNode NodeOfType(JsonObject graph, string type) =>
        graph["Nodes"]!.AsArray().Single(node => node!["$type"]!.GetValue<string>() == type)!;

    private static (Guid Id, Guid Input, Guid Output)[] Endpoints(GraphModel graph) =>
        [.. graph.AllConnections.Select(c => (c.Id.Value, c.Input.Value.Id, c.Output.Value.Id))];

    private static (Guid Id, Guid Input, Guid Output)[] Endpoints(JsonObject graph) =>
        [.. graph["AllConnections"]!.AsArray().Select(c => ((Guid)c!["Id"]!, (Guid)c["Input"]!, (Guid)c["Output"]!))];
}
