using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LIN.Cloud.Enterprise.Baion.Agent.Core.Implementations;
using LIN.Cloud.Enterprise.Baion.Contracts.Enums;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace LIN.Cloud.Enterprise.Baion.Agent.Core.Tests;

// El orquestador valida las credenciales antes del upgrade, así que el agente ve el rechazo como un
// código HTTP y no como un mensaje. Aquí un HttpListener hace de orquestador que responde ese código.
public class AgentConnectionWorkerTests : IDisposable
{
    private readonly HttpListener _listener = new();

    private readonly string _baseUri;

    public AgentConnectionWorkerTests()
    {
        var puerto = PuertoLibre();
        _baseUri = $"http://localhost:{puerto}/";
        _listener.Prefixes.Add(_baseUri);
        _listener.Start();
    }

    [Fact]
    public async Task Conexion_RechazadaCon401_DescartaLaCredencialGuardada()
    {
        var store = new FakeStateStore(Enrolado());

        await EjecutarUnIntentoAsync(store, HttpStatusCode.Unauthorized);

        var guardado = Assert.Single(store.Guardados);
        Assert.Null(guardado.ServerId);
        Assert.Null(guardado.AgentToken);
        Assert.Equal("maquina-de-prueba", guardado.MachineId);
    }

    [Fact]
    public async Task Conexion_RechazadaCon403_ConservaLaCredencial()
    {
        var store = new FakeStateStore(Enrolado());

        await EjecutarUnIntentoAsync(store, HttpStatusCode.Forbidden);

        Assert.Empty(store.Guardados);
    }

    [Fact]
    public async Task Conexion_SinEnrolarRechazadaCon401_NoTocaElEstado()
    {
        var store = new FakeStateStore(new AgentState { MachineId = "maquina-de-prueba" });

        await EjecutarUnIntentoAsync(store, HttpStatusCode.Unauthorized, enrollmentToken: "token-caducado");

        Assert.Empty(store.Guardados);
    }

    public void Dispose()
    {
        _listener.Close();
        GC.SuppressFinalize(this);
    }

    // Arranca el agente, responde a su primera conexión con el código indicado y lo para en cuanto
    // pide el retardo de reintento, que es justo después de terminar el intento.
    private async Task EjecutarUnIntentoAsync(FakeStateStore store, HttpStatusCode status, string? enrollmentToken = null)
    {
        var politica = new SignalingReconnectPolicy();
        var opciones = Options.Create(new AgentOptions { OrchestratorUri = _baseUri.Replace("http://", "ws://"), EnrollmentToken = enrollmentToken });
        var worker = new AgentConnectionWorker(store, new FakePlatform(), politica, [], new OrchestratorChannel(NullLogger<OrchestratorChannel>.Instance), opciones, NullLogger<AgentConnectionWorker>.Instance);

        using var plazo = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var servidor = ResponderAsync(status, plazo.Token);

        await worker.StartAsync(plazo.Token);

        try
        {
            await politica.PrimerReintento.WaitAsync(plazo.Token);
            await servidor;
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
            worker.Dispose();
        }
    }

    private async Task ResponderAsync(HttpStatusCode status, CancellationToken cancellationToken)
    {
        var contexto = await _listener.GetContextAsync().WaitAsync(cancellationToken);
        contexto.Response.StatusCode = (int)status;
        contexto.Response.Close();
    }

    private static AgentState Enrolado()
    {
        return new AgentState { MachineId = "maquina-de-prueba", ServerId = Guid.CreateVersion7(), AgentToken = "credencial-revocada" };
    }

    private static int PuertoLibre()
    {
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        return ((IPEndPoint)socket.LocalEndpoint).Port;
    }

    private sealed class FakeStateStore(AgentState inicial) : IAgentStateStore
    {
        private AgentState _actual = inicial;

        public List<AgentState> Guardados { get; } = [];

        public Task<AgentState> LoadAsync(CancellationToken cancellationToken)
        {
            return Task.FromResult(_actual);
        }

        public Task SaveAsync(AgentState state, CancellationToken cancellationToken)
        {
            _actual = state;
            Guardados.Add(state);
            return Task.CompletedTask;
        }
    }

    private sealed class SignalingReconnectPolicy : IReconnectPolicy
    {
        private readonly TaskCompletionSource _primerReintento = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task PrimerReintento => _primerReintento.Task;

        public TimeSpan GetDelay(int attempt)
        {
            _primerReintento.TrySetResult();
            return TimeSpan.FromMinutes(10);
        }
    }

    private sealed class FakePlatform : IPlatformInfoProvider
    {
        public ServerPlatform Platform => ServerPlatform.Linux;

        public string RuntimeIdentifier => "linux-x64";

        public string AgentVersion => "0.0.0-test";

        public string Hostname => "host-de-prueba";

        public int CoreCount => 1;

        public long TotalMemoryBytes => 1024;
    }
}
