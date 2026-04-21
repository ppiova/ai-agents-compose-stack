using Azure;
using Azure.AI.OpenAI;
using Azure.Core;
using Azure.Identity;
using DotNetEnv;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

Env.TraversePath().Load();

var endpoint = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT")
    ?? throw new InvalidOperationException("AZURE_OPENAI_ENDPOINT is not set.");
var deployment = Environment.GetEnvironmentVariable("AZURE_OPENAI_DEPLOYMENT_NAME") ?? "gpt-4o-mini";
var apiKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
var otlpEndpoint = Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")
    ?? "http://aspire-dashboard:18889";
var serviceName = Environment.GetEnvironmentVariable("OTEL_SERVICE_NAME") ?? "agent-workflow";

// ---- 1. OpenTelemetry: traces + metrics + logs → OTLP → Aspire Dashboard ----
var resource = ResourceBuilder.CreateDefault().AddService(serviceName);
const string activitySource = "AgentWorkflow";

using var tracerProvider = Sdk.CreateTracerProviderBuilder()
    .SetResourceBuilder(resource)
    .AddSource(activitySource)
    .AddSource("Microsoft.Agents.AI")
    .AddSource("Experimental.Microsoft.Extensions.AI")
    .AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint))
    .Build();

using var meterProvider = Sdk.CreateMeterProviderBuilder()
    .SetResourceBuilder(resource)
    .AddMeter("Microsoft.Agents.AI")
    .AddMeter("Experimental.Microsoft.Extensions.AI")
    .AddOtlpExporter(o => o.Endpoint = new Uri(otlpEndpoint))
    .Build();

using var loggerFactory = LoggerFactory.Create(b =>
{
    b.AddOpenTelemetry(o =>
    {
        o.SetResourceBuilder(resource);
        o.IncludeFormattedMessage = true;
        o.IncludeScopes = true;
        o.AddOtlpExporter(x => x.Endpoint = new Uri(otlpEndpoint));
    });
    b.AddConsole();
});
var log = loggerFactory.CreateLogger("workflow");

log.LogInformation("📡 OTLP exporter → {Endpoint} (service={Service})", otlpEndpoint, serviceName);
log.LogInformation("🌐 Aspire Dashboard UI: http://localhost:18888 (token printed in the aspire-dashboard logs)");

// ---- 2. Azure OpenAI chat client (instrumented) ----
var openAiClient = !string.IsNullOrWhiteSpace(apiKey)
    ? new AzureOpenAIClient(new Uri(endpoint), new AzureKeyCredential(apiKey))
    : new AzureOpenAIClient(new Uri(endpoint), ResolveCredential());

IChatClient instrumentedChat = new ChatClientBuilder(
        openAiClient.GetChatClient(deployment).AsIChatClient())
    .UseOpenTelemetry(loggerFactory: loggerFactory,
                     sourceName: "Experimental.Microsoft.Extensions.AI",
                     configure: o => o.EnableSensitiveData = true)
    .Build();

// ---- 3. Two specialized agents ----
var researcher = instrumentedChat.CreateAIAgent(
    name: "Researcher",
    instructions:
        "Sos un investigador técnico. Devolvé de 3 a 5 viñetas con datos concretos sobre el tema pedido, en español. " +
        "Cada viñeta debe ser autocontenida y accionable.");

var writer = instrumentedChat.CreateAIAgent(
    name: "Writer",
    instructions:
        "Sos un redactor técnico. Recibís viñetas de investigación y las convertís en una nota breve (<= 120 palabras) " +
        "clara y fluida, manteniendo el rigor técnico.");

// ---- 4. Run the sequential workflow over a topic list ----
var topics = args.Length > 0
    ? new[] { string.Join(' ', args) }
    : new[]
      {
          "Ventajas de ejecutar agentes de IA en contenedores Docker",
          "Cómo Docker Compose ayuda a orquestar workflows multi-agente",
          "Por qué OpenTelemetry es clave al desplegar agentes en producción",
      };

var source = new System.Diagnostics.ActivitySource(activitySource);

foreach (var topic in topics)
{
    using var activity = source.StartActivity("sequential-workflow");
    activity?.SetTag("workflow.topic", topic);

    log.LogInformation("🧪 Running workflow on topic: {Topic}", topic);

    var bullets = await researcher.RunAsync($"Tema: {topic}");
    log.LogInformation("🔬 Researcher done ({Chars} chars)", bullets.Text.Length);

    var article = await writer.RunAsync($"Convertí estas viñetas en una nota breve:\n\n{bullets.Text}");
    log.LogInformation("✍️  Writer done ({Chars} chars)", article.Text.Length);

    Console.WriteLine($"\n================  {topic}  ================");
    Console.WriteLine("\n[Researcher]\n" + bullets.Text);
    Console.WriteLine("\n[Writer]\n" + article.Text);
    Console.WriteLine("\n============================================\n");
}

log.LogInformation("✅ Workflow finished. Open the Aspire Dashboard to inspect traces, logs and metrics.");

// ----------------- helpers -----------------
static TokenCredential ResolveCredential() =>
    new ChainedTokenCredential(
        new AzureCliCredential(),
        new DefaultAzureCredential(includeInteractiveCredentials: false));
