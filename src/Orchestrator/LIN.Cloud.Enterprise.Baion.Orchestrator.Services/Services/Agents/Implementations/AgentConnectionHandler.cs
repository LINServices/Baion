using System;
using System.Net.WebSockets;
using System.Threading;
using System.Threading.Tasks;
using LIN.Cloud.Enterprise.Baion.Contracts;
using LIN.Cloud.Enterprise.Baion.Contracts.Messages;
using LIN.Cloud.Enterprise.Baion.Orchestrator.Messaging;
using LIN.Cloud.Enterprise.Baion.Orchestrator.Models.Dtos;
using LIN.Cloud.Enterprise.Baion.Orchestrator.Models.Results;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace LIN.Cloud.Enterprise.Baion.Orchestrator.Services.Implementations;

// Conduce un socket de agente de principio a fin. Cada operación contra la base abre su propio scope:
// la conexión vive horas y no puede quedarse con un DbContext abierto todo ese tiempo.
internal class AgentConnectionHandler(IServiceScopeFactory scopeFactory, IAgentRegistry registry, IMetricIngestQueue metricQueue, IScriptEventQueue scriptQueue, IAgentQueryDispatcher queryDispatcher, IAgentCommandSubscription subscription, IAgentPresenceBus presence, IOptions<OrchestratorOptions> options, TimeProvider timeProvider, ILogger<AgentConnectionHandler> logger) : IAgentConnectionHandler
{
    public async Task HandleAsync(WebSocket socket, AgentCredentialContext credentials, CancellationToken cancellationToken)
    {
        using var channel = new BaionMessageChannel(socket);

        var hello = await ReceiveHelloAsync(channel, cancellationToken);

        if (hello is null)
        {
            await RejectAsync(channel, socket, "agent.hello_expected", "Se esperaba un saludo antes de cualquier otro mensaje.", cancellationToken);
            return;
        }

        var (handshake, connection) = await CompleteHandshakeAsync(channel, socket, credentials, hello, cancellationToken);

        if (handshake is not { IsSuccess: true, Value: AgentSession session } || connection is null)
        {
            await RejectAsync(channel, socket, handshake.Error!.Code, handshake.Error.Message, cancellationToken);
            return;
        }

        try
        {
            var welcome = new WelcomeMessage(session.ServerId, session.TenantId, session.HeartbeatSeconds, session.MaxConcurrentExecutions) { AgentToken = session.IssuedAgentToken };
            await channel.SendAsync<ServerToAgentMessage>(welcome, cancellationToken);

            // Enlazar la clave de enrutado y anunciar la presencia es lo que hace que un comando emitido
            // en otra instancia acabe llegando a este socket.
            await subscription.SubscribeAsync(session.ServerId, cancellationToken);
            await AnnouncePresenceAsync(session, connected: true);

            logger.LogInformation("Agente del servidor {ServerId} conectado a la instancia {InstanceId}", session.ServerId, options.Value.InstanceId);

            await PumpAsync(channel, session, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            logger.LogInformation("Conexión del servidor {ServerId} cerrada por parada del orquestador", session.ServerId);
        }
        catch (BaionProtocolException exception)
        {
            logger.LogWarning("El agente del servidor {ServerId} violó el protocolo: {Motivo}", session.ServerId, exception.Message);
        }
        catch (WebSocketException exception)
        {
            logger.LogInformation("El socket del servidor {ServerId} se cortó: {Motivo}", session.ServerId, exception.Message);
        }
        finally
        {
            registry.Remove(connection);
            await UnsubscribeAsync(session);
            await MarkDisconnectedAsync(session);
            await AnnouncePresenceAsync(session, connected: false);
        }
    }

    // Un fallo al registrar el servidor tiene que volver como rechazo con motivo, no como un socket que
    // muere de golpe: el agente reintentaría en bucle sin saber nunca qué le pasa.
    // El socket se registra antes de guardar el handshake: si no cabe (ya hay otra conexión del mismo
    // servidor aquí), no se persiste nada y la credencial vigente sigue valiendo.
    private async Task<(Result<AgentSession> Handshake, WebSocketAgentConnection? Connection)> CompleteHandshakeAsync(BaionMessageChannel channel, WebSocket socket, AgentCredentialContext credentials, HelloMessage hello, CancellationToken cancellationToken)
    {
        WebSocketAgentConnection? connection = null;

        bool Admit(AgentSession session)
        {
            var candidata = new WebSocketAgentConnection(session.TenantId, session.ServerId, channel, socket);

            if (!registry.TryRegister(candidata))
                return false;

            connection = candidata;
            return true;
        }

        try
        {
            var handshake = await InScopeAsync(service => service.CompleteHandshakeAsync(credentials, hello, Admit, cancellationToken));

            if (handshake.IsFailure && connection is not null)
            {
                registry.Remove(connection);
                connection = null;
            }

            return (handshake, connection);
        }
        catch (Exception exception)
        {
            // Se registró el socket pero no llegó a guardarse el handshake: se suelta el hueco.
            if (connection is not null)
                registry.Remove(connection);

            logger.LogError(exception, "Falló el registro del servidor {MachineId} del tenant {TenantId}", hello.MachineId, credentials.TenantId);
            return (Result<AgentSession>.Failure(Error.Unexpected("agent.handshake_failed", "El orquestador no pudo registrar el servidor.")), null);
        }
    }

    // Lee el saludo con un plazo propio, para que un cliente mudo no ocupe la conexión indefinidamente.
    private async Task<HelloMessage?> ReceiveHelloAsync(BaionMessageChannel channel, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.Value.HandshakeTimeoutSeconds));

        try
        {
            return await channel.ReceiveAsync<AgentToServerMessage>(timeout.Token) as HelloMessage;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("Se agotó el plazo de saludo del agente");
            return null;
        }
        catch (BaionProtocolException exception)
        {
            logger.LogWarning("Saludo inválido de un agente: {Motivo}", exception.Message);
            return null;
        }
    }

    private async Task PumpAsync(BaionMessageChannel channel, AgentSession session, CancellationToken cancellationToken)
    {
        var abierto = true;

        while (abierto && !cancellationToken.IsCancellationRequested)
            abierto = await ReceiveAndDispatchAsync(channel, session, cancellationToken);
    }

    // Devuelve false cuando el agente cerró la conexión.
    private async Task<bool> ReceiveAndDispatchAsync(BaionMessageChannel channel, AgentSession session, CancellationToken cancellationToken)
    {
        var message = await channel.ReceiveAsync<AgentToServerMessage>(cancellationToken);

        if (message is null)
        {
            logger.LogInformation("El agente del servidor {ServerId} cerró la conexión", session.ServerId);
            return false;
        }

        await DispatchAsync(session, message, cancellationToken);
        return true;
    }

    private async Task DispatchAsync(AgentSession session, AgentToServerMessage message, CancellationToken cancellationToken)
    {
        var handling = message switch
        {
            HeartbeatMessage => TouchAsync(session, cancellationToken),

            // Encolar y seguir leyendo: escribir en la base desde aquí frenaría el socket.
            MetricsReportMessage report => Enqueued(metricQueue.TryEnqueue(new MetricSample(session.TenantId, session.ServerId, report))),

            // Igual que las métricas, las novedades de ejecución se encolan y se escriben fuera del socket.
            ScriptStartedMessage started => Enqueued(scriptQueue.TryEnqueue(new ScriptStartEvent(session.TenantId, started.ExecutionId, started.StartedAt))),
            ScriptOutputChunkMessage chunk => Enqueued(scriptQueue.TryEnqueue(new ScriptOutputEvent(session.TenantId, chunk.ExecutionId, chunk.Stream, chunk.Content))),
            ScriptCompletedMessage completed => Enqueued(scriptQueue.TryEnqueue(new ScriptCompletionEvent(session.TenantId, completed.ExecutionId, completed.Status, completed.ExitCode, completed.CompletedAt, completed.ErrorMessage))),

            // Respuesta a una consulta puntual: no toca la base, solo despierta a quien la espera.
            IAgentQueryReply => CompleteQuery(message),

            _ => LogUnhandled(session, message)
        };

        await handling;
    }

    private async Task TouchAsync(AgentSession session, CancellationToken cancellationToken)
    {
        await InScopeAsync(async service =>
        {
            await service.TouchAsync(session.TenantId, session.ServerId, cancellationToken);
            return true;
        });
    }

    private static Task Enqueued(bool accepted)
    {
        return Task.CompletedTask;
    }

    private Task CompleteQuery(AgentToServerMessage reply)
    {
        queryDispatcher.TryComplete(reply);
        return Task.CompletedTask;
    }

    private Task LogUnhandled(AgentSession session, AgentToServerMessage message)
    {
        logger.LogDebug("Mensaje {MessageType} del servidor {ServerId} sin manejador todavía", message.GetType().Name, session.ServerId);
        return Task.CompletedTask;
    }

    private async Task AnnouncePresenceAsync(AgentSession session, bool connected)
    {
        try
        {
            await presence.PublishAsync(new AgentPresenceChanged(session.TenantId, session.ServerId, options.Value.InstanceId, connected, timeProvider.GetUtcNow()), CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning("No se pudo anunciar la presencia del servidor {ServerId}: {Motivo}", session.ServerId, exception.Message);
        }
    }

    private async Task UnsubscribeAsync(AgentSession session)
    {
        try
        {
            await subscription.UnsubscribeAsync(session.ServerId, CancellationToken.None);
        }
        catch (Exception exception)
        {
            logger.LogWarning("No se pudo soltar la clave de enrutado del servidor {ServerId}: {Motivo}", session.ServerId, exception.Message);
        }
    }

    private async Task MarkDisconnectedAsync(AgentSession session)
    {
        try
        {
            // Sin el token de la conexión: el cierre debe registrarse aunque el orquestador esté parando.
            await InScopeAsync(async service =>
            {
                await service.MarkDisconnectedAsync(session.TenantId, session.ServerId, CancellationToken.None);
                return true;
            });
        }
        catch (Exception exception)
        {
            logger.LogError(exception, "No se pudo marcar como desconectado el servidor {ServerId}", session.ServerId);
        }
    }

    private async Task RejectAsync(BaionMessageChannel channel, WebSocket socket, string code, string reason, CancellationToken cancellationToken)
    {
        logger.LogWarning("Handshake de agente rechazado: {Code} — {Reason}", code, reason);

        try
        {
            await channel.SendAsync<ServerToAgentMessage>(new ConnectionRejectedMessage(code, reason), cancellationToken);
            await socket.CloseAsync(WebSocketCloseStatus.PolicyViolation, code, cancellationToken);
        }
        catch (WebSocketException)
        {
            // El agente ya se fue; no hay nada que informar.
        }
    }

    private async Task<TResult> InScopeAsync<TResult>(Func<IAgentEnrollmentService, Task<TResult>> work)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<IAgentEnrollmentService>());
    }
}
