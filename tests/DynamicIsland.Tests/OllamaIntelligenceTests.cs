using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DynamicIsland.App.Intelligence;
using DynamicIsland.App.Intelligence.Providers;
using DynamicIsland.App.Services;
using Xunit;
using Xunit.Abstractions;

namespace DynamicIsland.Tests
{
    public class OllamaIntelligenceTests
    {
        private readonly ITestOutputHelper _output;

        public OllamaIntelligenceTests(ITestOutputHelper output)
        {
            _output = output;
        }

        private sealed class StubHttpMessageHandler : HttpMessageHandler
        {
            private readonly Func<HttpRequestMessage, Task<HttpResponseMessage>> _handler;

            public StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> handler)
            {
                _handler = handler;
            }

            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
                => _handler(request);
        }

        private sealed class MockIntelligenceProvider : IIntelligenceProvider
        {
            private readonly Queue<AssistantResponse> _responses = new();
            public List<AssistantRequest> CapturedRequests { get; } = new();

            public string ProviderName => "MockProvider";
            public string ModelName => "mock-qwen";

            public void Enqueue(AssistantResponse response) => _responses.Enqueue(response);

            public Task<AssistantResponse> ChatAsync(AssistantRequest request, CancellationToken ct = default)
            {
                CapturedRequests.Add(request);
                if (_responses.Count == 0)
                {
                    return Task.FromResult(new AssistantResponse
                    {
                        Success = false,
                        ErrorType = IntelligenceErrorType.InvalidResponse,
                        ErrorMessage = "No mock responses left."
                    });
                }
                return Task.FromResult(_responses.Dequeue());
            }

            public Task<IntelligenceHealthResult> CheckHealthAsync(CancellationToken ct = default)
                => Task.FromResult(new IntelligenceHealthResult
                {
                    IsReachable = true,
                    IsModelAvailable = true,
                    ModelName = ModelName,
                    Message = "Mock healthy"
                });
        }

        [Fact]
        public async Task OllamaProvider_SendsNativeChatRequest_WithThinkFalseAndStreamFalse()
        {
            string? capturedBody = null;
            string? capturedUri = null;

            using var handler = new StubHttpMessageHandler(async req =>
            {
                capturedUri = req.RequestUri?.ToString();
                capturedBody = await req.Content!.ReadAsStringAsync();
                string respJson = JsonSerializer.Serialize(new
                {
                    message = new
                    {
                        role = "assistant",
                        content = "Hello! I am Buddy."
                    }
                });
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(respJson, Encoding.UTF8, "application/json")
                };
            });

            using var http = new HttpClient(handler);
            using var provider = new OllamaProvider("http://localhost:11434", "qwen3.5:4b", httpClient: http);

            var resp = await provider.ChatAsync(new AssistantRequest
            {
                Messages = new[] { new AssistantMessage { Role = "user", Content = "hi" } }
            });

            Assert.True(resp.Success);
            Assert.Equal("Hello! I am Buddy.", resp.Content);
            Assert.Equal("http://localhost:11434/api/chat", capturedUri);

            Assert.NotNull(capturedBody);
            using var doc = JsonDocument.Parse(capturedBody!);
            Assert.Equal("qwen3.5:4b", doc.RootElement.GetProperty("model").GetString());
            Assert.False(doc.RootElement.GetProperty("stream").GetBoolean());
            Assert.False(doc.RootElement.GetProperty("think").GetBoolean());
        }

        [Fact]
        public async Task OllamaProvider_HandlesModelNotFound_Gracefully()
        {
            using var handler = new StubHttpMessageHandler(_ =>
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.NotFound)
                {
                    Content = new StringContent("{\"error\":\"model 'qwen3.5:4b' not found\"}", Encoding.UTF8, "application/json")
                });
            });

            using var http = new HttpClient(handler);
            using var provider = new OllamaProvider("http://localhost:11434", "qwen3.5:4b", httpClient: http);

            var resp = await provider.ChatAsync(new AssistantRequest
            {
                Messages = new[] { new AssistantMessage { Role = "user", Content = "hi" } }
            });

            Assert.False(resp.Success);
            Assert.Equal(IntelligenceErrorType.ModelNotFound, resp.ErrorType);
            Assert.Contains("qwen3.5:4b", resp.ErrorMessage);
        }

        [Fact]
        public async Task BuddyBrain_MultiTurnToolLoop_ExecutesToolAndReturnsFinalAnswer()
        {
            var mockProvider = new MockIntelligenceProvider();

            using var argsDoc = JsonDocument.Parse("{\"query_type\":\"system_summary\"}");
            mockProvider.Enqueue(new AssistantResponse
            {
                Success = true,
                ToolCalls = new[]
                {
                    new AssistantToolCall
                    {
                        Id = "call_1",
                        Name = "get_system_info",
                        Arguments = argsDoc.RootElement.Clone()
                    }
                }
            });
            mockProvider.Enqueue(new AssistantResponse
            {
                Success = true,
                Content = "Your system is running Windows 11 and looks healthy."
            });

            var brain = new BuddyBrain(mockProvider, maxToolIterations: 3);
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("check my system status", p => states.Add(p));

            Assert.Equal(2, mockProvider.CapturedRequests.Count);
            Assert.Contains(mockProvider.CapturedRequests[1].Messages, m => m.Role == "tool" && m.ToolName == "get_system_info");
            Assert.Contains(states, s => s.State == BrainState.Executing);
            Assert.Equal(BrainState.Completed, states.Last().State);
            Assert.Equal("Your system is running Windows 11 and looks healthy.", states.Last().ResultText);
        }

        [Fact]
        public async Task BuddyBrain_BlocksDisallowedToolFromModel()
        {
            var mockProvider = new MockIntelligenceProvider();
            using var argsDoc = JsonDocument.Parse("{\"command\":\"rm -rf /\"}");

            mockProvider.Enqueue(new AssistantResponse
            {
                Success = true,
                ToolCalls = new[]
                {
                    new AssistantToolCall
                    {
                        Id = "call_bad",
                        Name = "run_powershell",
                        Arguments = argsDoc.RootElement.Clone()
                    }
                }
            });
            mockProvider.Enqueue(new AssistantResponse
            {
                Success = true,
                Content = "I cannot run arbitrary shell commands."
            });

            var brain = new BuddyBrain(mockProvider, maxToolIterations: 3);
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("run a shell script", p => states.Add(p));

            Assert.Equal(2, mockProvider.CapturedRequests.Count);
            var toolMsg = mockProvider.CapturedRequests[1].Messages.First(m => m.Role == "tool");
            Assert.Contains("not permitted", toolMsg.Content, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(BrainState.Completed, states.Last().State);
        }

        [Fact]
        public async Task BuddyBrain_CapsToolLoopAtMaxIterations()
        {
            var mockProvider = new MockIntelligenceProvider();
            using var argsDoc = JsonDocument.Parse("{\"query_type\":\"system_summary\"}");

            for (int i = 0; i < 4; i++)
            {
                mockProvider.Enqueue(new AssistantResponse
                {
                    Success = true,
                    ToolCalls = new[]
                    {
                        new AssistantToolCall
                        {
                            Id = $"call_{i}",
                            Name = "get_system_info",
                            Arguments = argsDoc.RootElement.Clone()
                        }
                    }
                });
            }

            var brain = new BuddyBrain(mockProvider, maxToolIterations: 2);
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("keep checking system status", p => states.Add(p));

            // Initial turn + 2 tool iterations = 3 requests max
            Assert.Equal(3, mockProvider.CapturedRequests.Count);
            Assert.Equal(BrainState.Completed, states.Last().State);
            Assert.Contains("maximum tool steps", states.Last().ResultText, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public void WindowsToolRegistry_IncludesScreenGuidanceTools()
        {
            Assert.Contains("inspect_ui_tree", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains("highlight_screen_element", WindowsToolRegistry.AllowedIntelligenceTools);

            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            Assert.Contains(defs, d => d.Name == "inspect_ui_tree");
            Assert.Contains(defs, d => d.Name == "highlight_screen_element");
        }

        [Fact]
        public async Task ExecuteTool_InspectUiTree_InvokesTestHook()
        {
            var prev = WindowsToolRegistry.UiInspectionHandler;
            bool called = false;
            try
            {
                WindowsToolRegistry.UiInspectionHandler = () =>
                {
                    called = true;
                    return new ToolExecutionResult(true, "[{\"name\":\"Save\",\"controlType\":\"Button\",\"x\":10,\"y\":20,\"width\":80,\"height\":30}]");
                };

                using var doc = JsonDocument.Parse("{}");
                var result = await WindowsToolRegistry.ExecuteToolAsync("inspect_ui_tree", doc.RootElement);

                Assert.True(called);
                Assert.True(result.Success);
                Assert.Contains("Save", result.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.UiInspectionHandler = prev;
            }
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"x\":\"10\",\"y\":20,\"width\":100,\"height\":40,\"label\":\"Save\"}")]
        [InlineData("{\"x\":10,\"y\":20,\"width\":0,\"height\":40,\"label\":\"Save\"}")]
        [InlineData("{\"x\":10,\"y\":20,\"width\":100,\"height\":-5,\"label\":\"Save\"}")]
        [InlineData("{\"x\":10,\"y\":20,\"width\":100,\"height\":40,\"label\":123}")]
        public async Task ExecuteTool_HighlightScreenElement_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("highlight_screen_element", doc.RootElement);

            Assert.False(result.Success);
        }

        [Fact]
        public async Task ExecuteTool_HighlightScreenElement_InvokesTestHookAndEvent()
        {
            var prev = WindowsToolRegistry.OverlayHighlightHandler;
            bool hookCalled = false;
            try
            {
                WindowsToolRegistry.OverlayHighlightHandler = (x, y, w, h, label) =>
                {
                    hookCalled = true;
                    return new ToolExecutionResult(true, $"Hooked {label} at {x},{y},{w},{h}");
                };

                using var doc = JsonDocument.Parse("{\"x\":100,\"y\":200,\"width\":120,\"height\":40,\"label\":\"Click Save\"}");
                var result = await WindowsToolRegistry.ExecuteToolAsync("highlight_screen_element", doc.RootElement);

                Assert.True(hookCalled);
                Assert.True(result.Success);
                Assert.Contains("Click Save", result.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.OverlayHighlightHandler = prev;
            }

            // Verify static event fires when test hook is null
            System.Windows.Rect? receivedRect = null;
            string? receivedLabel = null;
            Action<System.Windows.Rect, string> handler = (r, l) =>
            {
                receivedRect = r;
                receivedLabel = l;
            };

            WindowsToolRegistry.OverlayHighlightRequested += handler;
            try
            {
                using var doc2 = JsonDocument.Parse("{\"x\":50,\"y\":60,\"width\":90,\"height\":30,\"label\":\"Next\"}");
                var res2 = await WindowsToolRegistry.ExecuteToolAsync("highlight_screen_element", doc2.RootElement);

                Assert.True(res2.Success);
                Assert.NotNull(receivedRect);
                Assert.Equal(50, receivedRect!.Value.X);
                Assert.Equal(60, receivedRect.Value.Y);
                Assert.Equal(90, receivedRect.Value.Width);
                Assert.Equal(30, receivedRect.Value.Height);
                Assert.Equal("Next", receivedLabel);
            }
            finally
            {
                WindowsToolRegistry.OverlayHighlightRequested -= handler;
            }
        }

        [Fact]
        public async Task OllamaProvider_OmitsImagesWhenNull_AndIncludesRawBase64WhenPopulated()
        {
            var capturedBodies = new List<string>();
            using var handler = new StubHttpMessageHandler(async req =>
            {
                capturedBodies.Add(await req.Content!.ReadAsStringAsync());
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"message\":{\"role\":\"assistant\",\"content\":\"OK\"}}", Encoding.UTF8, "application/json")
                };
            });

            using var http = new HttpClient(handler);
            using var provider = new OllamaProvider("http://localhost:11434", "qwen3.5:4b", httpClient: http);

            // 1. Null Images -> "images" key omitted
            await provider.ChatAsync(new AssistantRequest
            {
                Messages = new[] { new AssistantMessage { Role = "user", Content = "hello" } }
            });

            using var doc1 = JsonDocument.Parse(capturedBodies[0]);
            var msg1 = doc1.RootElement.GetProperty("messages")[0];
            Assert.False(msg1.TryGetProperty("images", out _));

            // 2. Populated Images (with data URI prefix) -> raw base64 included without prefix
            await provider.ChatAsync(new AssistantRequest
            {
                Messages = new[]
                {
                    new AssistantMessage
                    {
                        Role = "user",
                        Content = "what is on my screen?",
                        Images = new List<string> { "data:image/png;base64,iVBORw0KGgoAAAANSUhEUg==" }
                    }
                }
            });

            using var doc2 = JsonDocument.Parse(capturedBodies[1]);
            var msg2 = doc2.RootElement.GetProperty("messages")[0];
            Assert.True(msg2.TryGetProperty("images", out var imgsProp));
            Assert.Equal(JsonValueKind.Array, imgsProp.ValueKind);
            Assert.Equal("iVBORw0KGgoAAAANSUhEUg==", imgsProp[0].GetString());
        }

        [Fact]
        public void VoiceEndpointingPolicy_Uses25SecondSafetyCapAnd1800msSilence()
        {
            Assert.Equal(TimeSpan.FromSeconds(25), VoiceEndpointingPolicy.DefaultMaxRecordingDuration);
            Assert.Equal(TimeSpan.FromMilliseconds(750), VoiceEndpointingPolicy.DefaultSilenceAfterSpeech);
            Assert.Equal(TimeSpan.FromSeconds(25), VoiceEndpointingPolicy.ResolveMaxSessionTimeout(null, isDictationActive: false));
            Assert.Equal(TimeSpan.FromSeconds(60), VoiceEndpointingPolicy.ResolveMaxSessionTimeout(null, isDictationActive: true));
            Assert.Equal(TimeSpan.FromSeconds(12), VoiceEndpointingPolicy.ResolveMaxSessionTimeout(TimeSpan.FromSeconds(12), isDictationActive: false));
        }

        [Theory]
        [InlineData("Open Notepad", "Notepad opened.", false)]
        [InlineData("This is a very long natural language voice question that exceeds the compact pill width", "Done", true)]
        [InlineData("System status", "Your system is running Windows 11 with 12 CPU threads and the battery is at 65%.", true)]
        [InlineData("Line 1\nLine 2", "OK", true)]
        public void VoiceEndpointingPolicy_DetectsOverflowTextCleanly(string? command, string? result, bool expectedOverflow)
        {
            Assert.Equal(expectedOverflow, VoiceEndpointingPolicy.ShouldShowOverflowBubble(command, result));
        }

        [Fact]
        public void WindowsToolRegistry_IncludesSafeUiTaskExecutionTools()
        {
            Assert.Contains("invoke_ui_element", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains("set_ui_element_text", WindowsToolRegistry.AllowedIntelligenceTools);

            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            Assert.Contains(defs, d => d.Name == "invoke_ui_element");
            Assert.Contains(defs, d => d.Name == "set_ui_element_text");
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"name\":123}")]
        [InlineData("{\"automationId\":true}")]
        [InlineData("{}")]
        public async Task ExecuteTool_InvokeUiElement_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("invoke_ui_element", doc.RootElement);

            Assert.False(result.Success);
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"name\":\"Search\",\"text\":123}")]
        [InlineData("{\"name\":\"Search\"}")]
        [InlineData("{\"text\":\"hello\"}")]
        public async Task ExecuteTool_SetUiElementText_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("set_ui_element_text", doc.RootElement);

            Assert.False(result.Success);
        }

        [Fact]
        public async Task ExecuteTool_InvokeAndSetText_InvokeTestHooks()
        {
            var prevInvoke = WindowsToolRegistry.UiInvokeHandler;
            var prevSetText = WindowsToolRegistry.UiSetTextHandler;
            bool invokeCalled = false;
            bool setTextCalled = false;

            try
            {
                WindowsToolRegistry.UiInvokeHandler = (id, name, type) =>
                {
                    invokeCalled = true;
                    return new ToolExecutionResult(true, $"Hook clicked {name} ({type})");
                };
                WindowsToolRegistry.UiSetTextHandler = (id, name, text) =>
                {
                    setTextCalled = true;
                    return new ToolExecutionResult(true, $"Hook typed '{text}' into {name}");
                };

                using var invokeDoc = JsonDocument.Parse("{\"name\":\"Save\",\"controlType\":\"Button\"}");
                var invokeRes = await WindowsToolRegistry.ExecuteToolAsync("invoke_ui_element", invokeDoc.RootElement);
                Assert.True(invokeCalled);
                Assert.True(invokeRes.Success);
                Assert.Contains("Save", invokeRes.ResultMessage);

                using var textDoc = JsonDocument.Parse("{\"name\":\"Search Box\",\"text\":\"TombBar\"}");
                var textRes = await WindowsToolRegistry.ExecuteToolAsync("set_ui_element_text", textDoc.RootElement);
                Assert.True(setTextCalled);
                Assert.True(textRes.Success);
                Assert.Contains("TombBar", textRes.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.UiInvokeHandler = prevInvoke;
                WindowsToolRegistry.UiSetTextHandler = prevSetText;
            }
        }

        [Theory]
        [InlineData("Delete")]
        [InlineData("Delete Account")]
        [InlineData("Send")]
        [InlineData("Submit Order")]
        [InlineData("Pay Now")]
        public async Task ExecuteTool_InvokeUiElement_RequiresConfirmationForRiskyButtons(string riskyName)
        {
            var prevInvoke = WindowsToolRegistry.UiInvokeHandler;
            bool executedWithoutConfirmation = false;
            try
            {
                WindowsToolRegistry.UiInvokeHandler = (id, name, type) =>
                {
                    executedWithoutConfirmation = true;
                    return new ToolExecutionResult(true, "Should not execute immediately");
                };

                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { name = riskyName }));
                var result = await WindowsToolRegistry.ExecuteToolAsync("invoke_ui_element", doc.RootElement);

                Assert.False(executedWithoutConfirmation);
                Assert.True(result.RequiresConfirmation);
                Assert.Equal("invoke_ui_element", result.PendingAction);
                Assert.Contains("confirm", result.ResultMessage, StringComparison.OrdinalIgnoreCase);

                var confirmed = await WindowsToolRegistry.ExecuteConfirmedInvokeUiElementAsync(result.PendingTarget);
                Assert.True(executedWithoutConfirmation);
                Assert.True(confirmed.Success);
            }
            finally
            {
                WindowsToolRegistry.UiInvokeHandler = prevInvoke;
            }
        }

        [Fact]
        public async Task BuddyBrain_CompoundCommand_BypassesFastPathAndReachesIntelligenceProvider()
        {
            var mockProvider = new MockIntelligenceProvider();
            mockProvider.Enqueue(new AssistantResponse
            {
                Success = true,
                Content = "I opened Notepad and clicked the File menu."
            });

            var brain = new BuddyBrain(mockProvider);
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("open notepad and click file", p => states.Add(p));

            Assert.Single(mockProvider.CapturedRequests);
            Assert.Equal(BrainState.Completed, states.Last().State);
            Assert.Contains("File menu", states.Last().ResultText);
        }

        [Fact]
        public async Task BuddyBrain_SingleCommand_HitsFastPathWithZeroLlmCalls()
        {
            var prevAppHandler = WindowsToolRegistry.ApplicationExecutionHandler;
            WindowsToolRegistry.ApplicationExecutionHandler = app => new ToolExecutionResult(true, $"Mock opened {app}");
            WindowsToolRegistry.ResetLaunchCooldowns();

            try
            {
                var mockProvider = new MockIntelligenceProvider();
                var brain = new BuddyBrain(mockProvider);
                var states = new List<BrainProgress>();

                await brain.ProcessSpeechAsync("open notepad", p => states.Add(p));

                Assert.Empty(mockProvider.CapturedRequests);
                Assert.Equal(BrainState.Completed, states.Last().State);
            }
            finally
            {
                WindowsToolRegistry.ApplicationExecutionHandler = prevAppHandler;
            }
        }

        [Fact]
        public void Settings_DefaultMaxToolIterations_IsThirty()
        {
            var defaults = new DynamicIslandSettings();
            Assert.Equal(30, defaults.MaxToolIterations);
        }

        [Fact]
        public void WindowsToolRegistry_IncludesDragScreenCoordinatesTool()
        {
            Assert.Contains("drag_screen_coordinates", WindowsToolRegistry.AllowedIntelligenceTools);
            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            Assert.Contains(defs, d => d.Name == "drag_screen_coordinates");
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"startX\":100,\"startY\":200,\"endX\":300}")]
        [InlineData("{\"startX\":\"100\",\"startY\":200,\"endX\":300,\"endY\":400}")]
        [InlineData("{\"startX\":100,\"startY\":200,\"endX\":300,\"endY\":400,\"button\":\"middle\"}")]
        public async Task ExecuteTool_DragScreenCoordinates_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("drag_screen_coordinates", doc.RootElement);
            Assert.False(result.Success);
        }

        [Fact]
        public async Task ExecuteTool_DragScreenCoordinates_InvokesTestHook()
        {
            var prev = WindowsToolRegistry.MouseDragHandler;
            bool called = false;
            try
            {
                WindowsToolRegistry.MouseDragHandler = (sx, sy, ex, ey, btn, lbl) =>
                {
                    called = true;
                    return new ToolExecutionResult(true, $"Mock dragged {btn} ({sx},{sy})->({ex},{ey}) [{lbl}]");
                };

                using var doc = JsonDocument.Parse("{\"startX\":400,\"startY\":350,\"endX\":700,\"endY\":350,\"button\":\"left\",\"label\":\"Draw line\"}");
                var result = await WindowsToolRegistry.ExecuteToolAsync("drag_screen_coordinates", doc.RootElement);

                Assert.True(called);
                Assert.True(result.Success);
                Assert.Contains("400,350", result.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.MouseDragHandler = prev;
            }
        }

        [Fact]
        public void WindowsToolRegistry_IncludesMouseAndKeyboardTools()
        {
            Assert.Contains("click_screen_coordinates", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains("type_text", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains("press_shortcut", WindowsToolRegistry.AllowedIntelligenceTools);

            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            Assert.Contains(defs, d => d.Name == "click_screen_coordinates");
            Assert.Contains(defs, d => d.Name == "type_text");
            Assert.Contains(defs, d => d.Name == "press_shortcut");
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"x\":\"100\",\"y\":200}")]
        [InlineData("{\"x\":100}")]
        [InlineData("{\"x\":100,\"y\":200,\"button\":\"middle\"}")]
        public async Task ExecuteTool_ClickScreenCoordinates_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("click_screen_coordinates", doc.RootElement);
            Assert.False(result.Success);
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"text\":123}")]
        [InlineData("{\"text\":\"hello\",\"pressEnter\":\"yes\"}")]
        public async Task ExecuteTool_TypeText_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("type_text", doc.RootElement);
            Assert.False(result.Success);
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"shortcut\":123}")]
        [InlineData("{\"shortcut\":\"win+r\"}")]
        [InlineData("{\"shortcut\":\"alt+f4\"}")]
        [InlineData("{\"shortcut\":\"ctrl+alt+delete\"}")]
        public async Task ExecuteTool_PressShortcut_RejectsInvalidAndDisallowedShortcuts(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", doc.RootElement);
            Assert.False(result.Success);
        }

        [Fact]
        public async Task ExecuteTool_MouseClickTypeAndShortcut_InvokeTestHooks()
        {
            var prevClick = WindowsToolRegistry.MouseClickHandler;
            var prevType = WindowsToolRegistry.TypeTextHandler;
            var prevShortcut = WindowsToolRegistry.ShortcutHandler;
            bool clickCalled = false;
            bool typeCalled = false;
            bool shortcutCalled = false;

            try
            {
                WindowsToolRegistry.MouseClickHandler = (x, y, btn, lbl) =>
                {
                    clickCalled = true;
                    return new ToolExecutionResult(true, $"Hook clicked {btn} at {x},{y} ({lbl})");
                };
                WindowsToolRegistry.TypeTextHandler = (text, enter) =>
                {
                    typeCalled = true;
                    return new ToolExecutionResult(true, $"Hook typed '{text}' enter={enter}");
                };
                WindowsToolRegistry.ShortcutHandler = shortcut =>
                {
                    shortcutCalled = true;
                    return new ToolExecutionResult(true, $"Hook pressed {shortcut}");
                };

                using var clickDoc = JsonDocument.Parse("{\"x\":250,\"y\":350,\"button\":\"left\",\"label\":\"Five\"}");
                var clickRes = await WindowsToolRegistry.ExecuteToolAsync("click_screen_coordinates", clickDoc.RootElement);
                Assert.True(clickCalled);
                Assert.True(clickRes.Success);

                using var typeDoc = JsonDocument.Parse("{\"text\":\"youtube.com\",\"pressEnter\":true}");
                var typeRes = await WindowsToolRegistry.ExecuteToolAsync("type_text", typeDoc.RootElement);
                Assert.True(typeCalled);
                Assert.True(typeRes.Success);

                using var shortcutDoc = JsonDocument.Parse("{\"shortcut\":\"ctrl+l\"}");
                var shortcutRes = await WindowsToolRegistry.ExecuteToolAsync("press_shortcut", shortcutDoc.RootElement);
                Assert.True(shortcutCalled);
                Assert.True(shortcutRes.Success);
            }
            finally
            {
                WindowsToolRegistry.MouseClickHandler = prevClick;
                WindowsToolRegistry.TypeTextHandler = prevType;
                WindowsToolRegistry.ShortcutHandler = prevShortcut;
            }
        }

        [Theory]
        [InlineData("\"not-an-object\"")]
        [InlineData("{\"seconds\":\"2\"}")]
        [InlineData("{}")]
        public async Task ExecuteTool_WaitSeconds_ValidatesJsonValueKind(string invalidJson)
        {
            using var doc = JsonDocument.Parse(invalidJson);
            var result = await WindowsToolRegistry.ExecuteToolAsync("wait_seconds", doc.RootElement);
            Assert.False(result.Success);
        }

        [Theory]
        [InlineData(0.1, 0.5)]
        [InlineData(2.5, 2.5)]
        [InlineData(12.0, 5.0)]
        public async Task ExecuteTool_WaitSeconds_ClampsRangeSafely(double requested, double expectedClamped)
        {
            var prev = WindowsToolRegistry.WaitSecondsHandler;
            double? observed = null;
            try
            {
                WindowsToolRegistry.WaitSecondsHandler = s =>
                {
                    observed = s;
                    return new ToolExecutionResult(true, $"Mock waited {s:F1}s");
                };

                using var doc = JsonDocument.Parse(JsonSerializer.Serialize(new { seconds = requested }));
                var result = await WindowsToolRegistry.ExecuteToolAsync("wait_seconds", doc.RootElement);

                Assert.Contains("wait_seconds", WindowsToolRegistry.AllowedIntelligenceTools);
                Assert.True(result.Success);
                Assert.Equal(expectedClamped, observed);
            }
            finally
            {
                WindowsToolRegistry.WaitSecondsHandler = prev;
            }
        }

        [Fact]
        public void BuddyDiagnostics_LogBrainTrace_CreatesDirectoryOnDemandWithoutThrowing()
        {
            string tempDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"tombbar_trace_test_{Guid.NewGuid():N}");
            string logPath = System.IO.Path.Combine(tempDir, "nested", "brain_trace.log");

            try
            {
                BuddyDiagnostics.LogBrainTrace("UnitTest", "Trace line 1", logPath);
                Assert.True(System.IO.File.Exists(logPath));
                string content = System.IO.File.ReadAllText(logPath);
                Assert.Contains("Trace line 1", content);
            }
            finally
            {
                try
                {
                    if (System.IO.Directory.Exists(tempDir))
                    {
                        System.IO.Directory.Delete(tempDir, recursive: true);
                    }
                }
                catch { }
            }
        }

        [Fact]
        public async Task BuddyBrain_OpenYouTubeAndSearch_BypassesFastPathAndReachesIntelligenceProvider()
        {
            var mockProvider = new MockIntelligenceProvider();
            mockProvider.Enqueue(new AssistantResponse
            {
                Success = true,
                Content = "Opened YouTube, clicked Search, and typed gta 5 video."
            });

            var brain = new BuddyBrain(mockProvider);
            var states = new List<BrainProgress>();

            await brain.ProcessSpeechAsync("open youtube and search for gta 5 video", p => states.Add(p));

            Assert.Single(mockProvider.CapturedRequests);
            Assert.Equal(BrainState.Completed, states.Last().State);
        }

        [Fact]
        public async Task BuddyBrain_SearchWhileYouTubeForeground_RoutesToIntelligenceProvider()
        {
            var prevFg = RunningWindowFinderService.MockForegroundWindowHandler;
            try
            {
                RunningWindowFinderService.MockForegroundWindowHandler = () => new RunningWindowInfo
                {
                    Handle = new IntPtr(9991),
                    Title = "YouTube - Google Chrome",
                    ProcessName = "chrome",
                    ProcessId = 9991
                };

                var mockProvider = new MockIntelligenceProvider();
                mockProvider.Enqueue(new AssistantResponse
                {
                    Success = true,
                    Content = "Searched YouTube in-page."
                });

                var brain = new BuddyBrain(mockProvider);
                var states = new List<BrainProgress>();

                await brain.ProcessSpeechAsync("search youtube for cats", p => states.Add(p));

                Assert.Single(mockProvider.CapturedRequests);
                Assert.Equal(BrainState.Completed, states.Last().State);
            }
            finally
            {
                RunningWindowFinderService.MockForegroundWindowHandler = prevFg;
            }
        }

        [Fact]
        public void AppPaths_AndSettingsService_MigrateLegacySettingsWithoutDataLoss()
        {
            string tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lara_paths_test_{Guid.NewGuid():N}");
            string legacyFile = System.IO.Path.Combine(tempRoot, "DynamicIsland", "settings.json");
            string newFile = System.IO.Path.Combine(tempRoot, "LARA", "settings.json");

            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(legacyFile)!);
                System.IO.File.WriteAllText(legacyFile, "{\"AutoHideDelaySeconds\":5,\"OllamaModel\":\"qwen3.5:4b\",\"MaxToolIterations\":8}");

                // 1. Migrates legacy settings into centralized path
                var settingsSvc = new SettingsService(newFile, legacyFile);
                Assert.True(System.IO.File.Exists(newFile));
                Assert.True(System.IO.File.Exists(legacyFile)); // Legacy file preserved safely
                Assert.Equal(5, settingsSvc.Settings.AutoHideDelaySeconds);
                Assert.Equal("qwen3.5:4b", settingsSvc.Settings.OllamaModel);

                // 2. Does not overwrite newer target settings on subsequent runs
                System.IO.File.WriteAllText(legacyFile, "{\"AutoHideDelaySeconds\":10}");
                var settingsSvc2 = new SettingsService(newFile, legacyFile);
                Assert.Equal(5, settingsSvc2.Settings.AutoHideDelaySeconds);
            }
            finally
            {
                try
                {
                    if (System.IO.Directory.Exists(tempRoot))
                        System.IO.Directory.Delete(tempRoot, recursive: true);
                }
                catch { }
            }
        }

        [Fact]
        public async Task UiAutomationService_InvokeElementAsync_PropagatesCancellationCleanly()
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await UiAutomationService.InvokeElementAsync(null, "NonExistentButton", null, cts.Token));
        }

        [Fact]
        public async Task BuddyBrain_CaptureScreenTool_AttachesBase64ImageToNextTurn()
        {
            var prev = WindowsToolRegistry.ScreenCaptureHandler;
            try
            {
                Assert.Contains("capture_screen", WindowsToolRegistry.AllowedIntelligenceTools);
                WindowsToolRegistry.ScreenCaptureHandler = () =>
                    new ToolExecutionResult(true, "Captured screen (0,0 1920x1080).", ImageBase64: "iVBORw0KGgoAAAANSUhEUg==");

                var mockProvider = new MockIntelligenceProvider();
                using var emptyArgs = JsonDocument.Parse("{}");
                mockProvider.Enqueue(new AssistantResponse
                {
                    Success = true,
                    ToolCalls = new[]
                    {
                        new AssistantToolCall
                        {
                            Id = "call_cap",
                            Name = "capture_screen",
                            Arguments = emptyArgs.RootElement.Clone()
                        }
                    }
                });
                mockProvider.Enqueue(new AssistantResponse
                {
                    Success = true,
                    Content = "I can see the screen."
                });

                var brain = new BuddyBrain(mockProvider);
                var states = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("what is on my screen right now", p => states.Add(p));

                Assert.Equal(2, mockProvider.CapturedRequests.Count);
                Assert.Contains(
                    mockProvider.CapturedRequests[1].Messages,
                    m => m.Role == "user" && m.Images != null && m.Images.Contains("iVBORw0KGgoAAAANSUhEUg=="));
                Assert.Equal(BrainState.Completed, states.Last().State);
            }
            finally
            {
                WindowsToolRegistry.ScreenCaptureHandler = prev;
            }
        }

        [Theory]
        [InlineData("notepad", "open notepad")]
        [InlineData("notpad", "open notepad")]
        [InlineData("calculater", "open calculator")]
        public async Task BuddyBrain_BareOrMisheardAppName_AsksConfirmationAndExecutesOnYes(string spoken, string expectedGuess)
        {
            var prevApp = WindowsToolRegistry.ApplicationExecutionHandler;
            string? launched = null;
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
            {
                launched = app;
                return new ToolExecutionResult(true, $"Opened {app}");
            };
            WindowsToolRegistry.ResetLaunchCooldowns();

            try
            {
                var mockProvider = new MockIntelligenceProvider();
                var brain = new BuddyBrain(mockProvider);
                var states = new List<BrainProgress>();

                await brain.ProcessSpeechAsync(spoken, p => states.Add(p));

                Assert.Equal(BrainState.AwaitingConfirmation, states.Last().State);
                Assert.Contains(expectedGuess, states.Last().DisplayText, StringComparison.OrdinalIgnoreCase);
                Assert.Equal("clarification", brain.PendingAction);
                Assert.Empty(mockProvider.CapturedRequests);

                // User confirms with "yes" -> executes guessed command
                states.Clear();
                await brain.ProcessSpeechAsync("yes", p => states.Add(p));
                Assert.Equal(BrainState.Completed, states.Last().State);
                Assert.NotNull(launched);
            }
            finally
            {
                WindowsToolRegistry.ApplicationExecutionHandler = prevApp;
            }
        }

        [Theory]
        [InlineData("what can you do?")]
        [InlineData("explain async and await")]
        [InlineData("hello")]
        public void BuddyBrain_TryGuessIntendedCommand_IgnoresConversationalPhrases(string phrase)
        {
            Assert.False(BuddyBrain.TryGuessIntendedCommand(phrase, out _));
        }

        // ══════════════════════════════════════════════════════════════════════
        // PHASE 6 & ACCEPTANCE TESTS (LIVE LOCAL OLLAMA qwen3.5:4b)
        // ══════════════════════════════════════════════════════════════════════

        [Fact]
        [Trait("Category", "LiveOllama")]
        public async Task LiveOllama_Phase6_ConnectionAndModelVerification()
        {
            using var provider = new OllamaProvider("http://localhost:11434", "qwen3.5:4b", TimeSpan.FromSeconds(45));

            var health = await provider.CheckHealthAsync();
            _output.WriteLine($"Health: Reachable={health.IsReachable}, ModelAvailable={health.IsModelAvailable}, Msg={health.Message}");

            Assert.True(health.IsReachable, health.Message);
            Assert.True(health.IsModelAvailable, health.Message);

            var resp = await provider.ChatAsync(new AssistantRequest
            {
                Messages = new[]
                {
                    new AssistantMessage { Role = "user", Content = "Reply with exactly: OLLAMA_OK" }
                }
            });

            _output.WriteLine($"Response: Success={resp.Success}, Latency={resp.LatencyMs}ms, Content='{resp.Content}'");
            Assert.True(resp.Success, resp.ErrorMessage);
            Assert.False(string.IsNullOrWhiteSpace(resp.Content));
            Assert.DoesNotContain("<think>", resp.Content, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        [Trait("Category", "LiveOllama")]
        public async Task LiveOllama_AcceptanceTests_1_Through_5()
        {
            using var provider = new OllamaProvider("http://localhost:11434", "qwen3.5:4b", TimeSpan.FromSeconds(45));
            var health = await provider.CheckHealthAsync();
            Assert.True(health.IsReachable && health.IsModelAvailable, health.Message);

            var prevAppHandler = WindowsToolRegistry.ApplicationExecutionHandler;
            var launchedApps = new List<string>();
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
            {
                launchedApps.Add(app);
                return new ToolExecutionResult(true, $"{app} opened successfully.");
            };

            try
            {
                var brain = new BuddyBrain(provider, maxToolIterations: 3);

                // TEST 1: "Hey Buddy, what can you do?"
                var t1States = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("what can you do?", p => t1States.Add(p));
                var t1Final = t1States.Last();
                _output.WriteLine($"TEST 1 Result ({t1Final.State}): {t1Final.ResultText}");
                Assert.Equal(BrainState.Completed, t1Final.State);
                Assert.False(string.IsNullOrWhiteSpace(t1Final.ResultText));

                // TEST 2: "Hey Buddy, explain what async and await mean in C#."
                var t2States = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("explain what async and await mean in C#.", p => t2States.Add(p));
                var t2Final = t2States.Last();
                _output.WriteLine($"TEST 2 Result ({t2Final.State}): {t2Final.ResultText}");
                Assert.Equal(BrainState.Completed, t2Final.State);
                Assert.False(string.IsNullOrWhiteSpace(t2Final.ResultText));

                // TEST 3: "Hey Buddy, check my system status."
                var t3States = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("check my system status.", p => t3States.Add(p));
                var t3Final = t3States.Last();
                _output.WriteLine($"TEST 3 States: {string.Join(" -> ", t3States.Select(s => $"{s.State}({s.ResultText})"))}");
                Assert.Equal(BrainState.Completed, t3Final.State);
                Assert.Contains(t3States, s => s.State == BrainState.Executing);
                Assert.False(string.IsNullOrWhiteSpace(t3Final.ResultText));

                // TEST 4: "Hey Buddy, open Visual Studio Code." (test both BuddyBrain & Qwen tool selection)
                var t4States = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("open Visual Studio Code", p => t4States.Add(p));
                var t4Final = t4States.Last();
                _output.WriteLine($"TEST 4 BuddyBrain Result ({t4Final.State}): {t4Final.ResultText}");
                Assert.Equal(BrainState.Completed, t4Final.State);
                Assert.NotEmpty(launchedApps);

                // Also verify Qwen itself selects open_application when asked naturally
                var qwenToolTest = await provider.ChatAsync(new AssistantRequest
                {
                    Messages = new[]
                    {
                        new AssistantMessage { Role = "user", Content = "Please open Visual Studio Code for me." }
                    },
                    Tools = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions()
                });
                _output.WriteLine($"TEST 4 Qwen Tool Selection: HasToolCalls={qwenToolTest.HasToolCalls}, Tools={string.Join(",", qwenToolTest.ToolCalls.Select(tc => tc.Name))}");
                Assert.True(qwenToolTest.Success, qwenToolTest.ErrorMessage);
                Assert.Contains(qwenToolTest.ToolCalls, tc => tc.Name == "open_application");

                // TEST 5: "Hey Buddy, what did I ask you previously?"
                var t5States = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("what did I ask you previously?", p => t5States.Add(p));
                var t5Final = t5States.Last();
                _output.WriteLine($"TEST 5 Result ({t5Final.State}): {t5Final.ResultText}");
                Assert.Equal(BrainState.Completed, t5Final.State);
                Assert.False(string.IsNullOrWhiteSpace(t5Final.ResultText));
            }
            finally
            {
                WindowsToolRegistry.ApplicationExecutionHandler = prevAppHandler;
            }
        }

        [Fact]
        public void TryGuessIntendedCommand_IsolatedCalculator_GuessesOpenCalculator()
        {
            bool matched = BuddyBrain.TryGuessIntendedCommand("calculator", out string guessed);
            Assert.True(matched);
            Assert.Equal("open calculator", guessed, ignoreCase: true);
        }

        [Theory]
        [InlineData("not beer")]
        [InlineData("not bear")]
        [InlineData("not paid")]
        [InlineData("not bad")]
        [InlineData("not pain")]
        [InlineData("not bed")]
        [InlineData("knot bed")]
        public void TryGuessIntendedCommand_NotepadPhoneticMishearings_GuessOpenNotepad(string misheard)
        {
            bool matched = BuddyBrain.TryGuessIntendedCommand(misheard, out string guessed);
            Assert.True(matched);
            Assert.Equal("open Notepad", guessed);
        }

        [Fact]
        public async Task ProcessSpeechAsync_RepeatedGuessDuringClarification_ExecutesInsteadOfLooping()
        {
            var prevHandler = WindowsToolRegistry.ApplicationExecutionHandler;
            string? launched = null;
            WindowsToolRegistry.ApplicationExecutionHandler = app =>
            {
                launched = app;
                return new ToolExecutionResult(true, $"{app} opened.");
            };

            try
            {
                var brain = new BuddyBrain(new MockIntelligenceProvider());

                // First turn: bare mishearing triggers clarification guess
                var firstTurn = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("not beer", p => firstTurn.Add(p));
                Assert.Equal(BrainState.AwaitingConfirmation, firstTurn.Last().State);

                // Second turn: user repeats "not paid" instead of saying "yes" -> should execute, not loop
                var secondTurn = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("not paid", p => secondTurn.Add(p));
                Assert.Equal(BrainState.Completed, secondTurn.Last().State);
                Assert.DoesNotContain(secondTurn, p => p.State == BrainState.AwaitingConfirmation);
            }
            finally
            {
                WindowsToolRegistry.ApplicationExecutionHandler = prevHandler;
            }
        }

        [Fact]
        public void TryMatchGenericOpenCommand_CommaAfterOpen_ExtractsTarget_AndSkipsDeicticThisApp()
        {
            Assert.True(BuddyBrain.TryMatchGenericOpenCommand("can you open, brio", out string target));
            Assert.Equal("brio", target);

            Assert.False(BuddyBrain.TryMatchGenericOpenCommand("open this application", out _));
            Assert.False(BuddyBrain.TryMatchGenericOpenCommand("open this", out _));
        }

        [Theory]
        [InlineData("brio", "brave")]
        [InlineData("fire cry 6", "far cry 6")]
        public void InstalledAppFinder_PhoneticSimilarity_ScoresAboveClarificationThreshold(string heard, string installed)
        {
            double score = InstalledAppFinderService.CalculateSimilarity(heard, installed);
            Assert.True(score >= 0.72, $"Expected '{heard}' vs '{installed}' >= 0.72, got {score:F3}");
        }

        [Fact]
        public async Task ProcessSpeechAsync_AiFollowUpQuestion_KeepsBarOpenInAwaitingConfirmation()
        {
            var prevHandler = WindowsToolRegistry.ApplicationExecutionHandler;
            WindowsToolRegistry.ApplicationExecutionHandler = _ => new ToolExecutionResult(false, "Could not locate application 'brio' on this system.");
            try
            {
                var mock = new MockIntelligenceProvider();
                mock.Enqueue(new AssistantResponse
                {
                    Success = true,
                    ToolCalls = new[]
                    {
                        new AssistantToolCall
                        {
                            Id = "tc1",
                            Name = "open_application",
                            Arguments = JsonDocument.Parse("{\"app_name\":\"brio\"}").RootElement
                        }
                    }
                });
                mock.Enqueue(new AssistantResponse
                {
                    Success = true,
                    Content = "I couldn't find brio. Which app would you like me to open?"
                });

                var brain = new BuddyBrain(mock);
                var states = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("open this application", p => states.Add(p));

                Assert.Equal(BrainState.AwaitingConfirmation, states.Last().State);
                Assert.Equal("clarification", brain.PendingAction);
            }
            finally
            {
                WindowsToolRegistry.ApplicationExecutionHandler = prevHandler;
            }
        }

        [Fact]
        public void InstalledAppFinder_BuildWhisperHotwordsHint_FormatsBoundedUniqueList()
        {
            var prev = InstalledAppFinderService.Instance.CachedApps;
            try
            {
                InstalledAppFinderService.Instance.SetAppsForTesting(new[]
                {
                    new InstalledAppEntry { DisplayName = "Brave", NormalizedName = "brave", LaunchTarget = "brave.exe" },
                    new InstalledAppEntry { DisplayName = "Brave", NormalizedName = "brave", LaunchTarget = "brave.exe" },
                    new InstalledAppEntry { DisplayName = "Far Cry 6", NormalizedName = "far cry 6", LaunchTarget = "fc6.exe" },
                    new InstalledAppEntry { DisplayName = "Notepad", NormalizedName = "notepad", LaunchTarget = "notepad.exe" }
                });

                string hint = InstalledAppFinderService.Instance.BuildWhisperHotwordsHint(maxApps: 10, maxChars: 100);
                Assert.Equal("Brave, Far Cry 6, Notepad", hint);
            }
            finally
            {
                InstalledAppFinderService.Instance.SetAppsForTesting(prev);
            }
        }

        [Fact]
        public async Task OllamaProvider_ChatStreamingAsync_StreamsTokensAndAggregatesFinalResponse()
        {
            string ndjson =
                "{\"message\":{\"role\":\"assistant\",\"content\":\"Hello \"},\"done\":false}\n" +
                "{\"message\":{\"role\":\"assistant\",\"content\":\"world!\"},\"done\":false}\n" +
                "{\"message\":{\"role\":\"assistant\",\"content\":\"\"},\"done\":true}\n";

            var handler = new StubHttpMessageHandler(_ =>
                Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK)
                {
                    Content = new StringContent(ndjson, System.Text.Encoding.UTF8, "application/x-ndjson")
                }));

            var provider = new OllamaProvider("http://localhost:11434", "qwen3.5:4b", httpClient: new HttpClient(handler));
            var partials = new List<string>();

            var resp = await provider.ChatStreamingAsync(
                new AssistantRequest { Messages = new[] { new AssistantMessage { Role = "user", Content = "hi" } } },
                partial => partials.Add(partial));

            Assert.True(resp.Success);
            Assert.Equal("Hello world!", resp.Content);
            Assert.Equal(new[] { "Hello ", "Hello world!" }, partials);
        }

        [Fact]
        public async Task GetActiveContext_ToolIsRegistered_AndInvokesActiveContextHandler()
        {
            Assert.Contains("get_active_context", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains(WindowsToolRegistry.GetSafeIntelligenceToolDefinitions(), d => d.Name == "get_active_context");

            var prev = WindowsToolRegistry.ActiveContextHandler;
            WindowsToolRegistry.ActiveContextHandler = () => new ToolExecutionResult(true, "{\"windowTitle\":\"File Explorer\",\"selectedItems\":[\"Notepad\"]}");
            try
            {
                using var doc = JsonDocument.Parse("{}");
                var result = await WindowsToolRegistry.ExecuteToolAsync("get_active_context", doc.RootElement);
                Assert.True(result.Success);
                Assert.Contains("File Explorer", result.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.ActiveContextHandler = prev;
            }
        }

        [Fact]
        public async Task FocusTimer_DeterministicCommandsAndToolExecution_WorkEndToEnd()
        {
            FocusTimerService.Instance.CancelTimer();
            try
            {
                Assert.True(BuddyBrain.TryMatchDeterministicCommand("set a 25 minute focus timer", out string toolName, out var args, out _));
                Assert.Equal("manage_timer", toolName);

                var startRes = await WindowsToolRegistry.ExecuteToolAsync(toolName, args);
                Assert.True(startRes.Success);
                Assert.Contains("25:00", startRes.ResultMessage);
                Assert.True(FocusTimerService.Instance.GetStatus().IsActive);

                Assert.True(BuddyBrain.TryMatchDeterministicCommand("cancel timer", out string cancelTool, out var cancelArgs, out _));
                var cancelRes = await WindowsToolRegistry.ExecuteToolAsync(cancelTool, cancelArgs);
                Assert.True(cancelRes.Success);
                Assert.False(FocusTimerService.Instance.GetStatus().IsActive);
            }
            finally
            {
                FocusTimerService.Instance.CancelTimer();
            }
        }

        [Fact]
        public void ToolDefinitions_CaptureScreenAndListOpenWindows_ClarifyVisualScope()
        {
            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            var listDef = defs.FirstOrDefault(d => d.Name == "list_open_windows");
            var captureDef = defs.FirstOrDefault(d => d.Name == "capture_screen");

            Assert.NotNull(listDef);
            Assert.NotNull(captureDef);
            Assert.Contains("capture_screen", listDef!.Description, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("full-screen", captureDef!.Description, StringComparison.OrdinalIgnoreCase);
        }

        [Theory]
        [InlineData("set at 10 seconds timer")]
        [InlineData("set for 10 seconds timer")]
        public void TryMatchDeterministicCommand_TimerWithPreposition_MatchesManageTimerSeconds10(string phrase)
        {
            Assert.True(BuddyBrain.TryMatchDeterministicCommand(phrase, out string toolName, out var args, out _));
            Assert.Equal("manage_timer", toolName);
            Assert.Equal("start", args.GetProperty("action").GetString());
            Assert.Equal(10, args.GetProperty("seconds").GetDouble());
            Assert.Equal(0, args.GetProperty("minutes").GetDouble());
        }

        [Fact]
        public async Task ProcessSpeechAsync_CaptureScreenReadOnlyQuestion_DoesNotInstructUnconditionalClicking()
        {
            var prevHandler = WindowsToolRegistry.ScreenCaptureHandler;
            WindowsToolRegistry.ScreenCaptureHandler = () =>
                new ToolExecutionResult(true, "Captured screen.", ImageBase64: "ZmFrZV9pbWFnZQ==");
            try
            {
                var mock = new MockIntelligenceProvider();
                mock.Enqueue(new AssistantResponse
                {
                    Success = true,
                    ToolCalls = new[]
                    {
                        new AssistantToolCall
                        {
                            Id = "tc_screen",
                            Name = "capture_screen",
                            Arguments = JsonDocument.Parse("{}").RootElement
                        }
                    }
                });
                mock.Enqueue(new AssistantResponse
                {
                    Success = true,
                    Content = "You have Visual Studio Code open on your screen."
                });

                var brain = new BuddyBrain(mock);
                var states = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("what is on my screen?", p => states.Add(p));

                Assert.Equal(BrainState.Completed, states.Last().State);
                Assert.Contains("Visual Studio Code", states.Last().ResultText);
                Assert.Equal(2, mock.CapturedRequests.Count);

                var secondRequestMessages = mock.CapturedRequests[1].Messages;
                var systemMsg = secondRequestMessages.First(m => m.Role == "system").Content;
                Assert.Contains("without calling click/type tools", systemMsg);

                var visionUserMsg = secondRequestMessages.Last(m => m.Role == "user" && m.Images != null && m.Images.Count > 0);
                Assert.Contains("without clicking or typing", visionUserMsg.Content);
                Assert.DoesNotContain("Use these exact screen coordinates for your next action", visionUserMsg.Content);
            }
            finally
            {
                WindowsToolRegistry.ScreenCaptureHandler = prevHandler;
            }
        }

        [Fact]
        public void InstalledAppFinder_SuffixStripping_And_IsDeterministicOpenBraveBrowser()
        {
            Assert.True(InstalledAppFinderService.CalculateSimilarity("brave browser", "brave") >= 0.90);
            Assert.True(InstalledAppFinderService.CalculateSimilarity("braille browser", "brave") >= 0.72);
            Assert.True(BuddyBrain.IsDeterministicCommand("open brave browser"));
        }

        [Fact]
        public async Task ScrollScreen_ToolRegistrationHandlerValidation_And_DeterministicMatch()
        {
            Assert.Contains("scroll_screen", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains(WindowsToolRegistry.GetSafeIntelligenceToolDefinitions(), d => d.Name == "scroll_screen");

            Assert.True(BuddyBrain.TryMatchDeterministicCommand("scroll down", out string toolName, out var detArgs, out _));
            Assert.Equal("scroll_screen", toolName);
            Assert.Equal("down", detArgs.GetProperty("direction").GetString());

            Assert.True(BuddyBrain.TryMatchDeterministicCommand("page up", out string upTool, out var upArgs, out _));
            Assert.Equal("scroll_screen", upTool);
            Assert.Equal("up", upArgs.GetProperty("direction").GetString());
            Assert.Equal(6, upArgs.GetProperty("amount").GetInt32());

            var prevHandler = WindowsToolRegistry.ScrollHandler;
            string? capturedDir = null;
            int capturedAmount = 0;
            WindowsToolRegistry.ScrollHandler = (dir, amount) =>
            {
                capturedDir = dir;
                capturedAmount = amount;
                return new ToolExecutionResult(true, $"Scrolled {dir} ({amount} notches).");
            };
            try
            {
                using var validDoc = JsonDocument.Parse("{\"direction\":\"down\"}");
                var res = await WindowsToolRegistry.ExecuteToolAsync("scroll_screen", validDoc.RootElement);
                Assert.True(res.Success);
                Assert.Equal("down", capturedDir);
                Assert.Equal(3, capturedAmount);

                using var invalidDoc = JsonDocument.Parse("{\"direction\":\"left\"}");
                var invalidRes = await WindowsToolRegistry.ExecuteToolAsync("scroll_screen", invalidDoc.RootElement);
                Assert.False(invalidRes.Success);
                Assert.Contains("Unsupported scroll direction", invalidRes.ResultMessage);
            }
            finally
            {
                WindowsToolRegistry.ScrollHandler = prevHandler;
            }
        }

        [Fact]
        public async Task AutoAttachScreenOnIntelligenceTurn_AttachesImageOnTurn0_And_OpenNewTabDeterministic()
        {
            Assert.True(BuddyBrain.TryMatchDeterministicCommand("open a new tab", out string tabTool, out var tabArgs, out _));
            Assert.Equal("press_shortcut", tabTool);
            Assert.Equal("ctrl+t", tabArgs.GetProperty("shortcut").GetString());

            Assert.True(BuddyBrain.TryMatchDeterministicCommand("new tab", out string tabTool2, out _, out _));
            Assert.Equal("press_shortcut", tabTool2);

            var prevHandler = WindowsToolRegistry.ScreenCaptureHandler;
            bool prevAutoAttach = BuddyBrain.AutoAttachScreenOnIntelligenceTurn;
            BuddyBrain.AutoAttachScreenOnIntelligenceTurn = true;
            WindowsToolRegistry.ScreenCaptureHandler = () =>
                new ToolExecutionResult(true, "Captured screen.", ImageBase64: "dHVybjBfaW1hZ2U=");
            try
            {
                var mock = new MockIntelligenceProvider();
                mock.Enqueue(new AssistantResponse
                {
                    Success = true,
                    Content = "I see your desktop."
                });

                var brain = new BuddyBrain(mock);
                var states = new List<BrainProgress>();
                await brain.ProcessSpeechAsync("what is on my screen?", p => states.Add(p));

                Assert.Equal(BrainState.Completed, states.Last().State);
                Assert.Single(mock.CapturedRequests);
                var turn0UserMsg = mock.CapturedRequests[0].Messages.First(m => m.Role == "user");
                Assert.NotNull(turn0UserMsg.Images);
                Assert.Single(turn0UserMsg.Images!);
                Assert.Equal("dHVybjBfaW1hZ2U=", turn0UserMsg.Images![0]);
            }
            finally
            {
                WindowsToolRegistry.ScreenCaptureHandler = prevHandler;
                BuddyBrain.AutoAttachScreenOnIntelligenceTurn = prevAutoAttach;
            }
        }

        [Fact]
        public async Task OpenUrl_And_SearchWeb_AcceptNewTab_And_SystemPromptIncludesGroundedRules()
        {
            Assert.Contains("open_url", WindowsToolRegistry.AllowedIntelligenceTools);
            Assert.Contains("search_web", WindowsToolRegistry.AllowedIntelligenceTools);

            var defs = WindowsToolRegistry.GetSafeIntelligenceToolDefinitions();
            var openUrlDef = defs.First(d => d.Name == "open_url");
            var searchWebDef = defs.First(d => d.Name == "search_web");

            string openUrlSchema = JsonSerializer.Serialize(openUrlDef.Parameters);
            string searchWebSchema = JsonSerializer.Serialize(searchWebDef.Parameters);
            Assert.Contains("\"new_tab\"", openUrlSchema);
            Assert.Contains("\"new_tab\"", searchWebSchema);

            var prevHandler = WindowsToolRegistry.UrlLaunchHandler;
            var launchedUrls = new List<string>();
            WindowsToolRegistry.UrlLaunchHandler = url =>
            {
                launchedUrls.Add(url);
                return new ToolExecutionResult(true, $"Launched {url}");
            };
            try
            {
                using var openUrlArgs = JsonDocument.Parse("{\"url\":\"https://example.com\",\"new_tab\":true}");
                var openUrlRes = await WindowsToolRegistry.ExecuteToolAsync("open_url", openUrlArgs.RootElement);
                Assert.True(openUrlRes.Success);

                using var searchArgs = JsonDocument.Parse("{\"query\":\"test query\",\"new_tab\":false}");
                var searchRes = await WindowsToolRegistry.ExecuteToolAsync("search_web", searchArgs.RootElement);
                Assert.True(searchRes.Success);

                Assert.Equal(2, launchedUrls.Count);
                Assert.Equal("https://example.com", launchedUrls[0]);
                Assert.Contains("test%20query", launchedUrls[1]);
            }
            finally
            {
                WindowsToolRegistry.UrlLaunchHandler = prevHandler;
            }

            var prevCap = WindowsToolRegistry.ScreenCaptureHandler;
            WindowsToolRegistry.ScreenCaptureHandler = () => null;
            try
            {
                var mock = new MockIntelligenceProvider();
                mock.Enqueue(new AssistantResponse { Success = true, Content = "Done." });

                var brain = new BuddyBrain(mock);
                await brain.ProcessSpeechAsync("hello", _ => { });

                Assert.Single(mock.CapturedRequests);
                string sysPrompt = mock.CapturedRequests[0].Messages.First(m => m.Role == "system").Content;
                Assert.Contains("new_tab: false", sysPrompt);
                Assert.Contains("inspect_ui_tree", sysPrompt);
                Assert.Contains("click_screen_coordinates", sysPrompt);
                Assert.Contains("NEVER highlight_screen_element", sysPrompt);
            }
            finally
            {
                WindowsToolRegistry.ScreenCaptureHandler = prevCap;
            }
        }

        [Fact]
        public void UiAutomationService_SyntheticDrawingCanvas_OnlyInjectedForDrawingAppsOrEmptyTrees()
        {
            Assert.False(UiAutomationService.ShouldInjectSyntheticDrawingCanvas(
                isDrawingApp: false, explicitCanvasQuery: false, hasAnyControls: true, hasLargeCanvas: false));
            Assert.True(UiAutomationService.ShouldInjectSyntheticDrawingCanvas(
                isDrawingApp: true, explicitCanvasQuery: false, hasAnyControls: true, hasLargeCanvas: false));
            Assert.True(UiAutomationService.ShouldInjectSyntheticDrawingCanvas(
                isDrawingApp: false, explicitCanvasQuery: true, hasAnyControls: true, hasLargeCanvas: false));
            Assert.True(UiAutomationService.ShouldInjectSyntheticDrawingCanvas(
                isDrawingApp: false, explicitCanvasQuery: false, hasAnyControls: false, hasLargeCanvas: false));
        }
    }
}
