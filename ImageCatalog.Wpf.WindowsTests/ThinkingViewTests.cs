using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ImageCatalog.Core;
using ImageCatalog.Ollama;
using ImageCatalog.Wpf.Features.StatusBar;

namespace ImageCatalog.Wpf.WindowsTests;

internal static partial class Program
{
    /// <summary>Holds the final response until the conversation has been shown and hidden.</summary>
    private sealed class ThinkingStream : MemoryStream
    {
        public TaskCompletionSource Continue { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private bool started;

        /// <summary>Emits one complete UTF-8 NDJSON record per read.</summary>
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken token = default)
        {
            if (started) await Continue.Task.WaitAsync(token);
            string line = started
                ? JsonSerializer.Serialize(new { done = true, message = new { content = """{"title":"Lac","description":"Une vue du lac.","keywords":["eau","lac","vue"]}""" } })
                : """{"done":false,"message":{"thinking":"Texte témoin"}}""";
            started = true;
            return Encoding.UTF8.GetBytes(line + "\n", buffer.Span);
        }
    }

    /// <summary>Counts requests independently of the viewer's polling cycle.</summary>
    private sealed class ThinkingTransport(ThinkingStream stream) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        /// <inheritdoc />
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(new HttpResponseMessage { Content = new StreamContent(stream) });
        }
    }

    /// <summary>Holds the preference bound to the toggle, as the status bar does in the application.</summary>
    private sealed class ThinkingPreference
    {
        public bool ShowThinking { get; set; }
    }

    /// <summary>Checks visibility, individual folding and reopening during a single real dispatcher session.</summary>
    private static async Task CheckThinkingViewAsync(bool background)
    {
        var stream = new ThinkingStream();
        var transport = new ThinkingTransport(stream);
        using var http = new HttpClient(transport) { BaseAddress = new Uri("http://localhost/") };
        var history = new Conversation();
        var viewer = new ConversationWindow(() => history) { DataContext = new ThinkingPreference(), ShowActivated = !background };
        try
        {
            viewer.Show();
            var toggle = (CheckBox)viewer.FindName("ShowThoughts");
            var panel = (Expander)viewer.FindName("ThoughtPanel");
            var text = (TextBox)viewer.FindName("ThoughtText");
            var pending = new OllamaClient(http, "test", history: history, think: "high")
                .AnalyzeReferencedAsync([1], new PersonReferences(1, 1, [], []), "", default);
            await WaitAsync(() => history.Snapshot().SingleOrDefault()?.Read().State == ExchangeState.Receiving);
            if (panel.IsVisible) throw new InvalidOperationException("Réflexion visible par défaut.");
            toggle.IsChecked = true;
            await WaitAsync(() => text.IsVisible && text.Text == "Texte témoin");
            panel.IsExpanded = false;
            await WaitAsync(() => text.Text.Length == 0);
            panel.IsExpanded = true;
            await WaitAsync(() => text.Text == "Texte témoin");
            toggle.IsChecked = false;
            await WaitAsync(() => !panel.IsVisible);
            stream.Continue.TrySetResult();
            await pending;
            toggle.IsChecked = true;
            await WaitAsync(() => text.IsVisible && text.Text == "Texte témoin");
            if (transport.Calls != 1) throw new InvalidOperationException("Inférence supplémentaire.");
        }
        finally
        {
            stream.Continue.TrySetResult();
            viewer.Close();
        }
    }
}
