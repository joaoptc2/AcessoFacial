using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using DoNetDrive.Core;
using DoNetDrive.Core.Command;
using DoNetDrive.Core.Connector;
using DoNetDrive.Core.Data;
using DoNetDrive.Protocol.Door8800;
using DoNetDrive.Protocol.Door.Door8800.Data;
using DoNetDrive.Protocol.Door.Door8800.Holiday;
using DoNetDrive.Protocol.Door.Door8800.SystemParameter.SearchControltor;
using DoNetDrive.Protocol.Door.Door8800.SystemParameter.SN;
using DoNetDrive.Protocol.Door.Door8800.SystemParameter.TCPSetting;
using DoNetDrive.Protocol.Door.Door8800.Time;
using DoNetDrive.Protocol.Door.Door8800.TimeGroup;
using DoNetDrive.Protocol.Fingerprint.Data.Transaction;
using DoNetDrive.Protocol.Fingerprint.Door.Remote;
using DoNetDrive.Protocol.Fingerprint.Person;
using DoNetDrive.Protocol.Fingerprint.SystemParameter;
using DoNetDrive.Protocol.Fingerprint.SystemParameter.Watch;
using DoNetDrive.Protocol.Fingerprint.Transaction;
using DotNetty.Buffers;
using HospitalAccess.Application.Diagnostics;
using HospitalAccess.Domain.Entities;
using HospitalAccess.Domain.Enums;
using HospitalAccess.Domain.Protocol;
using HospitalAccess.Gateway.Connections;
using HospitalAccess.Gateway.Imaging;
using PersonData = DoNetDrive.Protocol.Fingerprint.Data.Person;
using DataTimeGroup = DoNetDrive.Protocol.Door.Door8800.Data.TimeGroup;
using AlarmNs = DoNetDrive.Protocol.Fingerprint.Alarm;
using AbstractTransaction = DoNetDrive.Protocol.Transaction.AbstractTransaction;
// Desambigua entre os tipos do facial (Fingerprint) e os das controladoras de cartão (Door8800),
// que têm o mesmo nome. O push do 8190H entrega os tipos do namespace Fingerprint.
using CardTransaction = DoNetDrive.Protocol.Fingerprint.Data.Transaction.CardTransaction;
using SystemTransaction = DoNetDrive.Protocol.Fingerprint.Data.Transaction.SystemTransaction;
// Leitura de registros offline (Classe VIII): o tipo de banco e o resultado ficam no namespace
// Door8800 (o comando ReadTransactionDatabase em si é o do Fingerprint, já importado acima).
using TxDbType = DoNetDrive.Protocol.Door.Door8800.Transaction.e_TransactionDatabaseType;
using ReadTxDbResult = DoNetDrive.Protocol.Door.Door8800.Transaction.ReadTransactionDatabase_Result;
using TCPServerDetail = DoNetDrive.Core.Connector.TCPServer.TCPServerDetail;
using TCPServerClientDetail = DoNetDrive.Core.Connector.TCPServer.Client.TCPServerClientDetail;
using WriteKeepAliveInterval = DoNetDrive.Protocol.Door.Door8800.SystemParameter.KeepAliveInterval.WriteKeepAliveInterval;
using WriteKeepAliveInterval_Parameter = DoNetDrive.Protocol.Door.Door8800.SystemParameter.KeepAliveInterval.WriteKeepAliveInterval_Parameter;

namespace HospitalAccess.Gateway;

/// <summary>
/// Implementação concreta do gateway usando o SDK novo DoNetDrive.*.
/// ÚNICO componente que toca o hardware. Assinaturas confirmadas em TestClass.cs,
/// frmPerson.cs, frmDoor.cs e ConnectorAllocatorTestClass.cs do projeto de exemplo
/// DoNetDrive.Protocol.Fingerprint.Test, mais engenharia reversa (reflexão) do IL das
/// DLLs reais para o enum CommandDetailFactory.ConnectType (ver ControllerConnectionFactory).
/// </summary>
public sealed class DoNetDriveGateway : IDeviceGateway, IDisposable
{
    private readonly ControllerConnectionFactory _connections;
    private readonly ConnectorAllocator _allocator;
    private readonly TimeZoneInfo _deviceTimeZone;

    /// <summary>Controladores com monitoramento ativo, indexados por SN — usado para responder ao teste de conexão (0xA0).</summary>
    private readonly ConcurrentDictionary<string, Controller> _monitored = new();

    /// <summary>
    /// Última atividade de push (UTC) por SN — QUALQUER Door8800Transaction conta, inclusive
    /// keep-alive (0x22) e teste de conexão (0xA0). Prova só PRESENÇA (o aparelho está vivo e
    /// alcançável) — usada pela sonda do health-check.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _lastPushUtc = new();

    /// <summary>
    /// Último push de EVENTO (UTC) por SN — apenas CmdIndex 1–4 (autenticação, sensor, log de
    /// sistema, temperatura). Prova que o MONITORAMENTO (BeginWatch) está de fato entregando.
    /// O keep-alive 0x22 fica de fora de propósito: ele é do phone-home (independente do estado
    /// do watch — protocolo Classe I/IX), então contá-lo aqui suprimiria o re-arme para sempre
    /// num aparelho com keepalive ativo e monitoramento desligado.
    /// </summary>
    private readonly ConcurrentDictionary<string, DateTime> _lastEventPushUtc = new();

    /// <summary>
    /// Um lock por controlador (Id): serializa TODOS os comandos ao MESMO aparelho (sync, health,
    /// porta, leitura...). Sem isto, dois comandos concorrentes no mesmo controlador estouravam com
    /// CommandStatus_Timeout (ex.: um AddPersonAndImage de face colidindo com o heartbeat do
    /// health-check). Comandos a controladores DIFERENTES continuam em paralelo.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _controllerGates = new();

    /// <summary>
    /// Disjuntor por controlador: falhas consecutivas de protocolo abrem o circuito (cooldown
    /// exponencial) e os comandos passam a falhar rápido, sem tocar a rede — protege um aparelho
    /// degradado de continuar sendo martelado. Ver <see cref="ControllerCircuitBreaker"/>.
    /// </summary>
    private readonly ConcurrentDictionary<Guid, ControllerCircuitBreaker> _circuitBreakers = new();

    /// <summary>Sonda de prova de vida em andamento por controlador (ver <see cref="ProbeControllerAsync"/>).</summary>
    private readonly SharedInFlight<Guid, bool> _probes = new();

    /// <summary>
    /// Quantos comandos esperam a vez em cada controlador. O SemaphoreSlim não expõe a fila, e
    /// essa é justamente a informação que separa "o aparelho é lento" de "a fila é nossa".
    /// </summary>
    private readonly ConcurrentDictionary<Guid, int> _gateQueueDepth = new();

    /// <summary>Diagnóstico de desempenho. Nulo/desligado = custo zero no caminho do comando.</summary>
    public IDeviceTraceSink TraceSink { get; set; } = new NullDeviceTraceSink();

    private readonly ILogger<DoNetDriveGateway> _logger;

    /// <summary>Conexões abertas PELOS aparelhos no servidor phone-home (compartilhado com a fábrica de conexões).</summary>
    private readonly PhoneHomeSessions _phoneHome;
    private volatile bool _phoneHomeServerRunning;
    private TaskCompletionSource<bool>? _phoneHomeBind;
    /// <summary>SN ativo há menos que isto numa conexão não pode ser tomado por outro IP (ver OnPhoneHomeMessage).</summary>
    private TimeSpan _phoneHomeTakeoverGuard = TimeSpan.FromSeconds(60);
    private readonly CancellationTokenSource _phoneHomeSweep = new();

    public DoNetDriveGateway(ControllerConnectionFactory connections, TimeZoneInfo deviceTimeZone,
        ILogger<DoNetDriveGateway> logger, PhoneHomeSessions? phoneHome = null)
    {
        _connections = connections;
        _deviceTimeZone = deviceTimeZone;
        _logger = logger;
        _phoneHome = phoneHome ?? new PhoneHomeSessions();
        _allocator = ConnectorAllocator.GetAllocator();
        _allocator.TransactionMessage += OnTransactionMessage;
        _allocator.ClientOnline += OnPhoneHomeClientOnline;
        _allocator.ClientOffline += OnPhoneHomeClientOffline;
        _allocator.ConnectorConnectedEvent += OnConnectorConnected;
        _allocator.ConnectorClosedEvent += OnConnectorClosed;
        _allocator.ConnectorErrorEvent += OnConnectorError;
    }

    /// <summary>
    /// Reenvios NO FIO (SDK) do upload de face (AddPersonAndImage). O SDK re-emite cada comando
    /// falho RestartCount vezes antes de reportar erro; com o default por controlador (3), cada
    /// falha de upload custava o payload de ~120 KB em triplicata. O retry com backoff da
    /// aplicação é quem governa as novas tentativas, então 1 é o default correto aqui.
    /// Os demais comandos (leves) continuam usando o RestartCount do controlador.
    /// </summary>
    public int FaceUploadWireRetries { get; set; } = 1;

    /// <summary>
    /// Converte um horário UTC para o "relógio de parede" do fuso do aparelho. O campo de validade
    /// (Expiry) do controlador é BCD em horário LOCAL: o aparelho compara com o próprio relógio.
    /// Se enviarmos UTC, a validade fica adiantada (ex.: em UTC-3, o fim aparece 3h a mais no
    /// aparelho). Convertendo para o fuso do aparelho, a data enviada bate com o relógio dele.
    /// </summary>
    private DateTime ToDeviceWallClock(DateTime utc) => DeviceClock.ToWallClock(utc, _deviceTimeZone);

    /// <summary>
    /// Inversa de <see cref="ToDeviceWallClock"/>: os REGISTROS do aparelho (push, coleta offline,
    /// fotos) vêm com o relógio LOCAL do dispositivo. Antes usávamos <c>.ToUniversalTime()</c>, que
    /// converte pelo fuso do SO DO SERVIDOR — com o serviço rodando em UTC, o horário local ia para
    /// o banco como se já fosse UTC e os eventos apareciam atrasados (3h em UTC-3). Mesmo padrão do
    /// caminho HTTP phone-home (DeviceCallbackController.ParseDeviceTime).
    /// </summary>
    private DateTime FromDeviceWallClock(DateTime deviceLocal) => DeviceClock.FromWallClock(deviceLocal, _deviceTimeZone);

    public event EventHandler<DeviceAccessEvent>? AccessEventReceived;
    public event EventHandler<DeviceAlarmEvent>? AlarmEventReceived;

    // ----------------------------------------------------------------------------------
    // Execução verificada de comandos (antes: uma escrita que dava timeout passava como
    // sucesso silencioso). Agora todo comando confere o status final e lança em caso de
    // falha/cancelamento/timeout.
    // ----------------------------------------------------------------------------------

    // Tetos de segurança contra travamento SILENCIOSO do pipeline. Sem eles, um comando que o
    // SDK nunca completa (visto em produção: usuário 'Pending' eternamente, sem linha de status
    // nas demais portas e sem NENHUM log) segurava o gate do controlador e um worker da fila
    // PARA SEMPRE.
    //
    // O teto do COMANDO é derivado do que ele próprio pede (ver HardCapFor), e não mais um valor
    // fixo. A medição de 43h em 24 portas mostrou por que: um teto único de 3 min dimensionado
    // pelo comando mais pesado (foto de evento, 30s × 3 tentativas = 90s legítimos) fazia um
    // ReadWatchState — que precisa de 148 ms numa porta saudável — segurar a fila por 180 s numa
    // porta morta. Foram 290 comandos no teto, 14,5 h de espera pura: 64% de TODO o tempo de
    // comunicação do período.

    /// <summary>
    /// Espera máxima pela VEZ no controlador. Menor que o teto máximo de comando porque o que a
    /// justifica é "há comandos legítimos na minha frente", não "o da frente travou" — esse caso
    /// o teto do comando já resolve, e mais rápido agora.
    /// </summary>
    private static readonly TimeSpan GateWaitCap = TimeSpan.FromSeconds(90);

    /// <summary>
    /// Quanto esperar por ESTE comando: o que ele mesmo pede (timeout × tentativas), com metade
    /// disso de folga para a rede — ou o tempo de transferir a carga dele, o que for maior —,
    /// preso entre 10 s e 3 min.
    ///
    /// Derivar em vez de cravar é o que permite ser agressivo sem estrangular ninguém: o ReadSN
    /// de uma porta morta desiste em ~13 s em vez de 180 s, a foto de evento continua com os
    /// ~135 s de que precisa e o upload de face ganha o tempo da transferência em várias etapas.
    /// </summary>
    private static TimeSpan HardCapFor(INCommand cmd, int payloadBytes)
    {
        var detail = cmd.CommandDetail;
        // Sem detalhe legível, cai no teto máximo — o comportamento antigo, nunca pior que ele.
        return detail is null
            ? CommandHardCap.Max
            : CommandHardCap.For(detail.Timeout, detail.RestartCount, payloadBytes);
    }

    /// <param name="ct">
    /// Cancelamento do CHAMADOR (desligamento do host, requisição HTTP abortada). Importante: o
    /// SDK do fabricante não aceita token, então isto NÃO cancela o comando no aparelho — apenas
    /// para de esperar por ele e devolve o gate/worker na hora. O comando fica órfão e se resolve
    /// sozinho, do mesmo jeito que já acontecia ao estourar o teto duro.
    /// </param>
    private async Task RunAsync(INCommand cmd, string operation, Controller controller,
        bool bypassCircuit = false, CancellationToken ct = default,
        int payloadBytes = 0, long? userCode = null)
    {
        // Diagnóstico: mede espera na fila e duração SEPARADAMENTE. Desligado = nada é montado.
        var tracing = TraceSink.Enabled;
        var startedAtUtc = DateTime.UtcNow;
        var clock = tracing ? System.Diagnostics.Stopwatch.StartNew() : null;
        var queueWaitMs = 0;
        var queueDepth = 0;

        // Timeout e tentativas EFETIVOS, lidos ANTES de executar: o SDK altera o CommandDetail
        // durante a execução. Lidos no fim, como antes, todo upload de face bem-sucedido aparecia
        // no rastro de nov/2026 com 6000 ms (e os que falhavam com os 15000 pedidos).
        var effectiveTimeoutMs = cmd.CommandDetail?.Timeout ?? controller.TimeoutMs;
        var effectiveRetries = cmd.CommandDetail?.RestartCount ?? controller.RestartCount;

        void Trace(string outcome, string? error)
        {
            if (!tracing) return;
            TraceSink.Record(new DeviceCommandTraceRecord(
                startedAtUtc, controller.Id, controller.Name, controller.IpAddress,
                "SDK", operation, DeviceTraceContext.Trigger,
                queueWaitMs,
                (int)Math.Min(int.MaxValue, (clock?.ElapsedMilliseconds ?? 0) - queueWaitMs),
                queueDepth, outcome,
                error is { Length: > 300 } ? error[..300] : error,
                // Os do comando, não os do cadastro do aparelho: o upload de face sobe o timeout
                // para 15 s e as tentativas para 1.
                payloadBytes, effectiveTimeoutMs, effectiveRetries, userCode));
        }

        // Disjuntor: aparelho em cooldown (falhas consecutivas de protocolo) → falha rápida SEM
        // tocar a rede. O test-connection passa bypassCircuit=true (sonda manual de verdade).
        var breaker = _circuitBreakers.GetOrAdd(controller.Id, static _ => new ControllerCircuitBreaker());
        if (!bypassCircuit && breaker.OpenUntil(DateTime.UtcNow) is { } openUntil)
        {
            Trace(DeviceTraceOutcome.CircuitOpen, $"circuito aberto até {openUntil:O}");
            throw new DeviceCommandException(
                $"{operation} não enviado: circuito aberto para o controlador '{controller.Name}' " +
                $"({controller.IpAddress}:{controller.Port}) até {ToDeviceWallClock(openUntil):HH:mm:ss} — o aparelho não está " +
                "respondendo ao protocolo e a espera o protege de mais tráfego. Use 'Testar conexão' para sondar agora.");
        }

        // Serializa por controlador: nunca dois comandos ao mesmo aparelho ao mesmo tempo. O lock é
        // mantido só durante o comando (que tem timeout próprio = cmdDtl.Timeout), então não trava
        // indefinidamente. Controladores diferentes rodam em paralelo (locks distintos).
        // Cancelar aqui lança OperationCanceledException SEM adquirir o gate — por isso o
        // try/finally que solta o gate só começa depois desta linha.
        var gate = _controllerGates.GetOrAdd(controller.Id, static _ => new SemaphoreSlim(1, 1));

        // Entra na contagem ANTES de esperar e só sai ao LIBERAR o gate — não ao adquiri-lo.
        // Decrementar na aquisição contaria só quem está parado na fila, e o comando que está
        // EXECUTANDO some da conta: quatro comandos seriados apareciam como 0, 0, 1, 2 em vez
        // de 0, 1, 2, 3. O número tem que ser "quantos estavam na minha frente".
        queueDepth = _gateQueueDepth.AddOrUpdate(controller.Id, 1, static (_, n) => n + 1) - 1;
        var inQueue = true;
        void LeaveQueue()
        {
            if (!inQueue) return;
            inQueue = false;
            _gateQueueDepth.AddOrUpdate(controller.Id, 0, static (_, n) => n - 1);
        }

        bool acquired;
        try
        {
            acquired = await gate.WaitAsync(GateWaitCap, ct);
        }
        catch
        {
            LeaveQueue();
            throw;
        }
        finally
        {
            queueWaitMs = (int)(clock?.ElapsedMilliseconds ?? 0);
        }
        if (!acquired)
        {
            LeaveQueue();
            // Condição LOCAL (fila ocupada) — não conta como falha do aparelho no disjuntor.
            // Vira Failed + backoff no chamador em vez de pendurar o worker junto.
            Trace(DeviceTraceOutcome.GateBusy, "fila do controlador ocupada");
            throw new DeviceCommandException(
                $"{operation} não iniciou: o controlador '{controller.Name}' ({controller.IpAddress}:{controller.Port}) " +
                $"está ocupado há mais de {GateWaitCap.TotalSeconds:F0}s com um comando anterior (possível comando pendurado no SDK).");
        }

        // Reconfere o disjuntor JÁ COM A VEZ. A conferência da entrada não basta: na meia-abertura
        // vários comandos passam por ela juntos e fazem fila; o primeiro falha e reabre o circuito,
        // mas os outros já estavam do lado de dentro e executavam mesmo assim, um depois do outro.
        // Foi o que a medição de nov/2026 mostrou no Quarto 9 — porta morta recebendo até sete
        // uploads de face seguidos de 22,5 s cada, e bloqueando o monitoramento atrás deles.
        // Recusar aqui conta como circuito aberto, não como falha: o aparelho não foi tocado.
        if (!bypassCircuit && breaker.OpenUntil(DateTime.UtcNow) is { } reopenedUntil)
        {
            gate.Release();
            LeaveQueue();
            Trace(DeviceTraceOutcome.CircuitOpen, $"circuito reaberto na fila, aberto até {reopenedUntil:O}");
            throw new DeviceCommandException(
                $"{operation} não enviado: o circuito do controlador '{controller.Name}' ({controller.IpAddress}:{controller.Port}) " +
                $"reabriu enquanto o comando aguardava a vez — a porta acabou de falhar com o comando anterior. " +
                $"Nova tentativa após {ToDeviceWallClock(reopenedUntil):HH:mm:ss}.");
        }

        try
        {
            try
            {
                // Teto calculado ANTES de entregar o comando ao SDK, que altera o CommandDetail
                // durante a execução (ver effectiveTimeoutMs).
                var capDoComando = HardCapFor(cmd, payloadBytes);
                var commandTask = _allocator.AddCommandAsync(cmd);

                // Teto DURO independente do timeout interno do SDK: se a promessa nunca completar,
                // abandona o comando (órfão inofensivo — o aparelho já não está respondendo) e
                // libera o gate/worker. Sem isto o await podia ficar pendurado para sempre.
                // O CTS é ligado ao token do chamador e CANCELADO no finally: sem isso, cada
                // comando bem-sucedido deixava um Task.Delay de 3 min vivo até disparar sozinho —
                // com health-check e fila sobre 30 aparelhos, uma população constante de timers.
                using var hardCap = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var timeoutTask = Task.Delay(capDoComando, hardCap.Token);
                var finished = await Task.WhenAny(commandTask, timeoutTask);
                hardCap.Cancel();

                if (finished != commandTask)
                {
                    // Chegou aqui por cancelamento do chamador ou por estouro do teto — são
                    // situações diferentes e o chamador trata cada uma de um jeito.
                    ct.ThrowIfCancellationRequested();

                    throw new DeviceCommandException(
                        $"{operation} excedeu o teto de {capDoComando.TotalSeconds:F0}s sem resposta do SDK no controlador " +
                        $"'{controller.Name}' ({controller.IpAddress}:{controller.Port}) — comando abandonado.");
                }
                await commandTask; // propaga a exceção do SDK, se houver
            }
            catch (DeviceCommandException)
            {
                throw;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                // Desligamento/abandono do chamador não é falha do aparelho: não pode contar no
                // disjuntor nem virar Failed+backoff. Propaga puro.
                throw;
            }
            catch (Exception ex)
            {
                throw new DeviceCommandException(
                    $"{operation} falhou no controlador '{controller.Name}' ({controller.IpAddress}:{controller.Port}): {ex.Message}", ex);
            }

            var status = cmd.GetStatus();
            if (status is null || status.IsFaulted || status.IsCanceled)
            {
                var reason = status?.IsCanceled == true ? "cancelado/timeout"
                    : status?.IsFaulted == true ? "falha reportada pelo controlador"
                    : "comando não confirmado";
                throw new DeviceCommandException(
                    $"{operation} não confirmado pelo controlador '{controller.Name}' ({controller.IpAddress}:{controller.Port}): {reason}.");
            }

            breaker.RecordSuccess();
            Trace(DeviceTraceOutcome.Success, null);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Abandono do chamador não é falha do aparelho — medir como tal poluiria a análise.
            Trace(DeviceTraceOutcome.Canceled, null);
            throw;
        }
        catch (DeviceCommandException ex)
        {
            // "excedeu o teto" e "não confirmado: cancelado/timeout" são estouro de TEMPO; os
            // demais são erro reportado. A distinção importa: um diz que o aparelho não
            // respondeu, o outro que ele respondeu recusando.
            var timedOut = ex.Message.Contains("excedeu o teto", StringComparison.OrdinalIgnoreCase)
                || ex.Message.Contains("cancelado/timeout", StringComparison.OrdinalIgnoreCase);
            Trace(timedOut ? DeviceTraceOutcome.Timeout : DeviceTraceOutcome.Failed, ex.Message);

            // Falha DE PROTOCOLO (timeout/erro/abandono) conta no disjuntor.
            if (breaker.RecordFailure(DateTime.UtcNow) is { } until)
                _logger.LogWarning(
                    "Disjuntor ABERTO para o controlador {Controller} ({Ip}) até {Until:HH:mm:ss} após falhas consecutivas de protocolo — comandos em espera para proteger o aparelho.",
                    controller.Name, controller.IpAddress, ToDeviceWallClock(until));
            throw;
        }
        finally
        {
            gate.Release();
            LeaveQueue();
        }
    }

    private async Task<TResult> RunAsync<TResult>(INCommand cmd, string operation, Controller controller,
        bool bypassCircuit = false, CancellationToken ct = default,
        int payloadBytes = 0, long? userCode = null) where TResult : class
    {
        await RunAsync(cmd, operation, controller, bypassCircuit, ct, payloadBytes, userCode);
        return cmd.getResult() as TResult
            ?? throw new DeviceCommandException(
                $"{operation} não retornou resultado do controlador '{controller.Name}' ({controller.IpAddress}:{controller.Port}).");
    }

    public async Task<string> ReadSerialNumberAsync(Controller controller, CancellationToken ct = default)
    {
        // bypassCircuit: o "Testar conexão" é a sonda MANUAL — precisa alcançar o aparelho mesmo
        // com o disjuntor aberto; um sucesso aqui fecha o circuito (RecordSuccess no RunAsync).
        var cmd = new ReadSN(_connections.CreateCommandDetail(controller));
        var result = await RunAsync<SN_Result>(cmd, "ReadSN", controller, bypassCircuit: true, ct: ct);
        return Encoding.ASCII.GetString(result.SNBuf).TrimEnd('\0');
    }

    /// <summary>Se o disjuntor deste controlador está aberto, devolve até quando (UTC); senão null.</summary>
    public DateTime? GetCircuitOpenUntilUtc(Guid controllerId) =>
        _circuitBreakers.TryGetValue(controllerId, out var breaker) ? breaker.OpenUntil(DateTime.UtcNow) : null;

    /// <summary>Sem disjuntor criado = a porta nunca falhou, então conta como viva.</summary>
    public bool IsControllerHealthy(Guid controllerId) =>
        !_circuitBreakers.TryGetValue(controllerId, out var breaker) || breaker.IsHealthy;

    public async Task<AddFaceResult> AddPersonWithFaceAsync(Controller controller, User user, byte[] faceJpg, int timeGroup, CancellationToken ct = default)
    {
        // Requisito de hardware: JPG, 480x640, <= 120KB (Classe 11 / Appendix do protocolo).
        // Falha aqui é do ARQUIVO, não do aparelho: devolvemos um código permanente em vez de
        // deixar a exceção subir, senão o chamador classifica como transitória e reenvia a mesma
        // foto quebrada a cada varredura, para sempre.
        byte[] converted;
        try
        {
            converted = FaceImageConverter.ConvertImage(faceJpg, 480, 640, 122880);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new AddFaceResult(false, FaceUploadCode.InvalidImage,
                $"A foto cadastrada não pôde ser preparada para o aparelho: {ex.Message.TrimEnd('.')}. " +
                "Envie uma foto nova pelo cadastro do usuário.");
        }

        var person = new PersonData
        {
            UserCode = user.UserCode,
            PName = user.Name,
            TimeGroup = timeGroup,
        };
        if (user.ValidUntil is { } validUntil)
            person.Expiry = ToDeviceWallClock(validUntil);
        if (user.CardNumber is { } cardNumber)
            person.CardData = cardNumber;

        // Feriado é default-deny no 8190H (protocolo §8.1 campo 14): a pessoa só passa num
        // feriado nº i se o bit i estiver ligado. Sem isso, qualquer feriado cadastrado barra
        // TODOS os funcionários (evento 18). Habilitamos os 30 slots de feriado que o sistema
        // gerencia para usuários permanentes; a restrição de feriado fica reservada a cenários
        // específicos, não é o default acidental de "bitmap zerado = bloqueado".
        if (user.Type == UserType.Permanent)
        {
            for (var holidayGroup = 1; holidayGroup <= 30; holidayGroup++)
                person.SetHolidayValue(holidayGroup, true);
        }

        var identification = new IdentificationData(1, converted); // File Type 1 = foto de pessoa
        var par = new AddPersonAndImage_Parameter(person, identification)
        {
            // WaitRepeatMessage só funciona em firmware >= v4.28 (aviso do README).
            WaitRepeatMessage = controller.SupportsWaitRepeatMessage,
        };

        var cmdDtl = _connections.CreateCommandDetail(controller);
        cmdDtl.RestartCount = Math.Max(1, FaceUploadWireRetries);
        // Payload pesado (~120 KB): o TimeoutMs do cadastro (default 3 s) é apertado para a
        // transferência + gravação num aparelho lento — mesmo piso dos outros comandos pesados
        // (ClearAllPersons usa 15 s; fotos de evento, 30 s). Visto em produção como
        // CommandStatus_Timeout num aparelho degradado.
        cmdDtl.Timeout = Math.Max(controller.TimeoutMs, 15000);
        var cmd = new AddPeosonAndImage(cmdDtl, par); // grafia confirmada no SDK
        await RunAsync(cmd, "AddPersonAndImage", controller, ct: ct,
            payloadBytes: converted.Length, userCode: user.UserCode);

        return MapAddFaceResult(cmd.getResult() as AddPersonAndImage_Result);
    }

    private static AddFaceResult MapAddFaceResult(AddPersonAndImage_Result? result)
    {
        if (result is null)
        {
            // Handle 0 no protocolo (Classe 11 / 0x3B 0x01) = usuário inexistente / recusado.
            return new AddFaceResult(false, FaceUploadCode.UserNotFound,
                "Controlador recusou a operação (handle 0 / usuário inexistente).");
        }

        // Falha ao gravar o cadastro da PESSOA (perfil) é distinta da foto — não mascarar como
        // problema de imagem.
        if (!result.UserUploadStatus)
        {
            return new AddFaceResult(false, FaceUploadCode.UserNotFound,
                "Controlador não gravou o cadastro da pessoa (perfil recusado).");
        }

        // A lista de status da imagem pode vir vazia (nenhum dado adicional aceito).
        if (result.IdDataUploadStatus is not { Count: > 0 })
        {
            return new AddFaceResult(false, FaceUploadCode.CrcFailure,
                "Controlador não retornou status do upload da foto/feature code.");
        }

        var status = result.IdDataUploadStatus[0];
        var repeatUser = result.IdDataRepeatUser is { Count: > 0 } ? result.IdDataRepeatUser[0] : 0;
        return status switch
        {
            1 => new AddFaceResult(true, FaceUploadCode.Ok, null),
            2 => new AddFaceResult(false, FaceUploadCode.FeatureCodeUnidentifiable,
                "Feature code não identificável na foto."),
            3 => new AddFaceResult(false, FaceUploadCode.NoFaceInPhoto,
                "Nenhum rosto reconhecível na foto."),
            4 => new AddFaceResult(false, FaceUploadCode.Duplicate,
                $"Foto/feature code duplicado (usuário existente: {repeatUser}).", repeatUser),
            _ => new AddFaceResult(false, FaceUploadCode.CrcFailure,
                $"Falha de verificação CRC32 no upload (status retornado: {status})."),
        };
    }

    /// <summary>
    /// Cadastra/atualiza uma pessoa SEM biometria facial — usado para visitantes, que são
    /// identificados apenas pelo QR (o leitor lê o QR como "cartão" e valida contra a pessoa
    /// cadastrada). A validade nativa do controlador (Person.Expiry) e o grupo de horário são
    /// gravados, de modo que o próprio dispositivo bloqueia o acesso após o vencimento — a gestão
    /// (criar/remover) é feita pelo sistema. Protocolo §8.1 (campos Validade e TimeGroup).
    /// </summary>
    public async Task AddPersonWithoutFaceAsync(Controller controller, User user, int timeGroup, CancellationToken ct = default)
    {
        var person = new PersonData
        {
            UserCode = user.UserCode,
            PName = user.Name,
            TimeGroup = timeGroup,
        };
        if (user.ValidUntil is { } validUntil)
            person.Expiry = ToDeviceWallClock(validUntil);
        if (user.CardNumber is { } cardNumber)
            person.CardData = cardNumber;

        var par = new AddPerson_Parameter(new List<PersonData> { person });
        var addCmdDtl = _connections.CreateCommandDetail(controller);
        addCmdDtl.Timeout = Math.Max(controller.TimeoutMs, 15000); // demo oficial usa 15 s para escrita de pessoa
        var cmd = new AddPerson(addCmdDtl, par);
        await RunAsync(cmd, "AddPerson", controller, ct: ct, userCode: user.UserCode);

        if (cmd.getResult() is WritePerson_Result { FailTotal: > 0 })
            throw new DeviceCommandException(
                $"AddPerson não gravou a pessoa {user.UserCode} no controlador '{controller.Name}'.");
    }

    public async Task DeletePersonAsync(Controller controller, uint userCode, CancellationToken ct = default)
    {
        var person = new PersonData { UserCode = userCode };
        var par = new DeletePerson_Parameter(new List<PersonData> { person });
        var cmdDtl = _connections.CreateCommandDetail(controller);
        cmdDtl.Timeout = Math.Max(controller.TimeoutMs, 15000); // demo oficial usa 15 s para delete de pessoa
        var cmd = new DeletePerson(cmdDtl, par);
        await RunAsync(cmd, "DeletePerson", controller, ct: ct, userCode: userCode);

        // O aparelho pode responder OK ao comando e ainda assim reportar falha por pessoa
        // (FailTotal) — sem esta checagem, marcávamos 'Revoked' com a pessoa AINDA cadastrada
        // no aparelho (visto em produção: contagem de usuários não diminuía após revogar).
        if (cmd.getResult() is WritePerson_Result { FailTotal: > 0 })
            throw new DeviceCommandException(
                $"DeletePerson não removeu a pessoa {userCode} do controlador '{controller.Name}' " +
                "(o aparelho reportou falha para este cadastro).");
    }

    /// <summary>
    /// Apaga TODAS as pessoas cadastradas no controlador (protocolo §8.2, 0x07 0x02). Usado no
    /// "resincronizar forçado", que limpa o dispositivo e reenvia os cadastros do sistema.
    /// </summary>
    public async Task ClearAllPersonsAsync(Controller controller, CancellationToken ct = default)
    {
        var cmdDtl = _connections.CreateCommandDetail(controller);
        cmdDtl.Timeout = Math.Max(controller.TimeoutMs, 15000); // apagar a base pode demorar
        var cmd = new ClearPersonDataBase(cmdDtl);
        await RunAsync(cmd, "ClearPersonDataBase", controller, ct: ct);
    }

    /// <summary>
    /// Dispara o alarme de incêndio no controlador (protocolo §5, 0x04 0x01 0x00). Usado no
    /// acionamento de emergência/evacuação.
    /// </summary>
    public async Task TriggerFireAlarmAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new AlarmNs.SendFireAlarm.WriteSendFireAlarm(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "SendFireAlarm", controller, ct: ct);
    }

    /// <summary>
    /// Reinicia o controlador agora (comando RequireRestart do SDK). O aparelho fica fora do ar
    /// por um tempo (reboot físico) — qualquer comando enviado nessa janela falha normalmente e
    /// o disjuntor por controlador cuida do backoff. Não validado contra hardware real.
    /// </summary>
    public async Task RebootAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new RequireRestart(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "RequireRestart", controller, ct: ct);
    }

    /// <summary>
    /// Drena os registros de autenticação armazenados no controlador (Classe VIII) que ainda não
    /// foram coletados, avançando o ponteiro de leitura (AutoWriteReadIndex) — defesa em
    /// profundidade para não perder eventos ocorridos com o servidor fora do ar. Retorna os
    /// eventos normalizados; a deduplicação (por SN + nº de série do registro) fica a cargo de
    /// quem persiste. Não validado contra hardware real.
    /// </summary>
    public async Task<IReadOnlyList<DeviceAccessEvent>> CollectAccessRecordsAsync(Controller controller, CancellationToken ct = default)
    {
        var events = new List<DeviceAccessEvent>();

        // Guarda-limite para não girar indefinidamente se o firmware não zerar 'readable'.
        for (var round = 0; round < 1000 && !ct.IsCancellationRequested; round++)
        {
            var cmdDtl = _connections.CreateCommandDetail(controller);
            cmdDtl.Timeout = Math.Max(controller.TimeoutMs, 15000);
            var par = new ReadTransactionDatabase_Parameter((int)TxDbType.OnCardTransaction, 50)
            {
                AutoWriteReadIndex = true, // avança o ponteiro de 'não lidos'
            };
            var cmd = new ReadTransactionDatabase(cmdDtl, par);
            var result = await RunAsync<ReadTxDbResult>(cmd, "ReadTransactionDatabase", controller, ct: ct);

            var count = 0;
            foreach (var record in result.TransactionList)
            {
                if (record is not CardTransaction card) continue;
                events.Add(BuildAccessEvent(controller.SerialNumber, card));
                count++;
            }

            if (result.readable <= 0 || count == 0) break;
        }

        return events;
    }

    public async Task OpenDoorAsync(Controller controller, CancellationToken ct = default)
    {
        // O 8190H (A33_Face) tem um único relé de porta por controlador; o comando de
        // desbloqueio remoto (Classe 3 / Remote Unlock) não recebe índice de relé.
        var cmd = new OpenDoor(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "OpenDoor", controller, ct: ct);
    }

    public async Task CloseDoorAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new CloseDoor(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "CloseDoor", controller, ct: ct);
    }

    public async Task HoldDoorOpenAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new HoldDoor(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "HoldDoor", controller, ct: ct);
    }

    public async Task LockDoorAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new LockDoor(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "LockDoor", controller, ct: ct);
    }

    public async Task UnlockDoorAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new UnlockDoor(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "UnlockDoor", controller, ct: ct);
    }

    public async Task<ControllerNetworkInfo> ReadNetworkSettingsAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new ReadTCPSetting(_connections.CreateCommandDetail(controller), false);
        var result = await RunAsync<ReadTCPSetting_Result>(cmd, "ReadTCPSetting", controller, ct: ct);

        var tcp = result.TCP;
        return new ControllerNetworkInfo(tcp.mMAC, tcp.mIP, tcp.mIPMask, tcp.mIPGateway, tcp.mDNS, tcp.mDNSBackup,
            tcp.mUDPPort, tcp.mServerIP, tcp.mServerAddr, tcp.mServerPort, tcp.mAutoIP);
    }

    public async Task WriteNetworkSettingsAsync(Controller controller, ControllerNetworkInfo info, CancellationToken ct = default)
    {
        var tcp = new TCPDetail
        {
            mMAC = info.Mac,
            mIP = info.Ip,
            mIPMask = info.IpMask,
            mIPGateway = info.IpGateway,
            mDNS = info.Dns,
            mDNSBackup = info.DnsBackup,
            mTCPPort = controller.Port,
            mUDPPort = info.UdpPort,
            mServerIP = info.ServerIp,
            mServerAddr = info.ServerAddr,
            mServerPort = info.ServerPort,
            mProtocolType = 1,
            mAutoIP = info.AutoIp,
        };

        var par = new WriteTCPSetting_Parameter(tcp) { UDPBroadcast = false };
        var cmd = new WriteTCPSetting(_connections.CreateCommandDetail(controller), par);
        await RunAsync(cmd, "WriteTCPSetting", controller, ct: ct);
    }

    /// <summary>
    /// Varredura por broadcast UDP (SN "0000000000000000" / senha "FFFFFFFF", valores especiais
    /// do SDK — ver ControllerConnectionFactory.CreateBroadcastDetail). Cada controlador que
    /// responde dispara CommandCompleteEvent separadamente; coletamos durante a janela de tempo.
    /// Não validado contra hardware real.
    /// </summary>
    public async Task<IReadOnlyList<DiscoveredController>> DiscoverControllersAsync(int udpPort, TimeSpan scanDuration, CancellationToken ct = default)
    {
        var found = new List<DiscoveredController>();
        var cmdDtl = _connections.CreateBroadcastDetail(udpPort);

        // Sem bind UDP local prévio a resposta em broadcast dos dispositivos não é recebida.
        _allocator.OpenForciblyConnect(cmdDtl.Connector);

        void OnComplete(object? sender, CommandEventArgs e)
        {
            if (e.Result is not SearchControltor_Result result) return;
            if (string.IsNullOrWhiteSpace(result.SN) || result.SN.Length != 16) return;

            lock (found)
            {
                if (!found.Exists(f => f.SerialNumber == result.SN))
                    found.Add(new DiscoveredController(result.SN, result.TCP?.mIP ?? string.Empty, result.TCP?.mMAC ?? string.Empty));
            }
        }

        cmdDtl.CommandCompleteEvent += OnComplete;
        try
        {
            var searchId = (ushort)Random.Shared.Next(1, ushort.MaxValue);
            // UDPBroadcast=true é obrigatório: sem ele o frame não é enviado como broadcast
            // (o default do parâmetro é false). O demo oficial seta este flag na busca.
            var par = new SearchControltor_Parameter(searchId) { UDPBroadcast = true };
            var cmd = new SearchControltor(cmdDtl, par);
            var fireAndForget = _allocator.AddCommandAsync(cmd);
            _ = fireAndForget.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            await Task.Delay(scanDuration, ct);
        }
        finally
        {
            cmdDtl.CommandCompleteEvent -= OnComplete;
        }

        lock (found) { return found.ToList(); }
    }

    public async Task<DateTime> ReadControllerTimeAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new ReadTime(_connections.CreateCommandDetail(controller));
        var result = await RunAsync<ReadTime_Result>(cmd, "ReadTime", controller, ct: ct);
        return result.ControllerDate;
    }

    public async Task SyncControllerTimeAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new WriteTime(_connections.CreateCommandDetail(controller)); // grava o horário atual deste servidor
        await RunAsync(cmd, "WriteTime", controller, ct: ct);
    }

    public async Task SyncHolidaysAsync(Controller controller, IReadOnlyList<HolidayEntry> holidays, CancellationToken ct = default)
    {
        await RunAsync(new ClearHoliday(_connections.CreateCommandDetail(controller)), "ClearHoliday", controller, ct: ct);

        if (holidays.Count == 0) return;

        var list = holidays.Select(h => new HolidayDetail
        {
            Index = h.Index,
            HolidayType = h.HolidayType,
            Holiday = h.RepeatsYearly ? new DateTime(2000, h.Date.Month, h.Date.Day) : h.Date,
        }).ToList();

        var par = new AddHoliday_Parameter(list);
        var cmd = new AddHoliday(_connections.CreateCommandDetail(controller), par);
        await RunAsync(cmd, "AddHoliday", controller, ct: ct);
    }

    /// <summary>
    /// Grava os 64 grupos de horário de uma vez (AddTimeGroup é uma substituição completa, não
    /// incremental — grupos sem definição na nossa base ficam "sempre fechado" naquele dia).
    /// </summary>
    public async Task SyncTimeGroupsAsync(Controller controller, IReadOnlyList<TimeGroupEntry> groups, CancellationToken ct = default)
    {
        var byGroupNumber = groups.ToDictionary(g => g.GroupNumber);
        var weekGroups = new List<DataTimeGroup.WeekTimeGroup>(64);

        for (var groupNumber = 1; groupNumber <= 64; groupNumber++)
        {
            var week = new DataTimeGroup.WeekTimeGroup(8);
            if (byGroupNumber.TryGetValue(groupNumber, out var entry))
            {
                foreach (var seg in entry.Segments)
                {
                    var day = week.GetItem(seg.Weekday);
                    var segment = day.GetItem(seg.SegmentIndex);
                    segment.SetBeginTime(seg.Begin.Hour, seg.Begin.Minute);
                    segment.SetEndTime(seg.End.Hour, seg.End.Minute);
                }
            }
            weekGroups.Add(week);
        }

        var par = new AddTimeGroup_Parameter(weekGroups);
        var cmd = new AddTimeGroup(_connections.CreateCommandDetail(controller), par);
        await RunAsync(cmd, "AddTimeGroup", controller, ct: ct);
    }

    public async Task<AlarmSettingsSnapshot> ReadAlarmSettingsAsync(Controller controller, CancellationToken ct = default)
    {
        var blacklistCmd = new AlarmNs.BlacklistAlarm.ReadBlacklistAlarm(_connections.CreateCommandDetail(controller));
        var blacklist = await RunAsync<AlarmNs.BlacklistAlarm.ReadBlacklistAlarm_Result>(blacklistCmd, "ReadBlacklistAlarm", controller, ct: ct);

        var tamperCmd = new AlarmNs.AntiDisassemblyAlarm.ReadAntiDisassemblyAlarm(_connections.CreateCommandDetail(controller));
        var tamper = await RunAsync<AlarmNs.AntiDisassemblyAlarm.ReadAntiDisassemblyAlarm_Result>(tamperCmd, "ReadAntiDisassemblyAlarm", controller, ct: ct);

        var illegalCmd = new AlarmNs.IllegalVerificationAlarm.ReadIllegalVerificationAlarm(_connections.CreateCommandDetail(controller));
        var illegal = await RunAsync<AlarmNs.IllegalVerificationAlarm.ReadIllegalVerificationAlarm_Result>(illegalCmd, "ReadIllegalVerificationAlarm", controller, ct: ct);

        var duressCmd = new AlarmNs.AlarmPassword.ReadAlarmPassword(_connections.CreateCommandDetail(controller));
        var duress = await RunAsync<AlarmNs.AlarmPassword.ReadAlarmPassword_Result>(duressCmd, "ReadAlarmPassword", controller, ct: ct);

        var timeoutCmd = new AlarmNs.OpenDoorTimeoutAlarm.ReadOpenDoorTimeoutAlarm(_connections.CreateCommandDetail(controller));
        var timeout = await RunAsync<AlarmNs.OpenDoorTimeoutAlarm.ReadOpenDoorTimeoutAlarm_Result>(timeoutCmd, "ReadOpenDoorTimeoutAlarm", controller, ct: ct);

        var legalCmd = new AlarmNs.LegalVerificationCloseAlarm.ReadLegalVerificationCloseAlarm(_connections.CreateCommandDetail(controller));
        var legal = await RunAsync<AlarmNs.LegalVerificationCloseAlarm.ReadLegalVerificationCloseAlarm_Result>(legalCmd, "ReadLegalVerificationCloseAlarm", controller, ct: ct);

        return new AlarmSettingsSnapshot(
            FireAlarmEnabled: false, // SDK não expõe leitura do estado do alarme de incêndio, só escrita (SetFireAlarm).
            BlacklistAlarmEnabled: blacklist.IsAlarm,
            TamperAlarmEnabled: tamper.IsUse,
            IllegalVerificationAlarmEnabled: illegal.IsUse,
            IllegalVerificationTimes: illegal.Times,
            DuressAlarmEnabled: duress.Use,
            DuressPassword: duress.Password,
            OpenDoorTimeoutAlarmEnabled: timeout.IsUse,
            OpenDoorTimeoutSeconds: timeout.AllowTime,
            LegalVerificationCloseAlarmEnabled: legal.IsUse,
            DuressMode: duress.AlarmOption == 0 ? 1 : duress.AlarmOption);
    }

    public async Task WriteAlarmSettingsAsync(Controller controller, AlarmSettingsSnapshot settings, CancellationToken ct = default)
    {
        await RunAsync(new AlarmNs.SetFireAlarm(_connections.CreateCommandDetail(controller), settings.FireAlarmEnabled),
            "SetFireAlarm", controller, ct: ct);

        await RunAsync(new AlarmNs.BlacklistAlarm.WriteBlacklistAlarm(
            _connections.CreateCommandDetail(controller),
            new AlarmNs.BlacklistAlarm.WriteBlacklistAlarm_Parameter(settings.BlacklistAlarmEnabled)),
            "WriteBlacklistAlarm", controller, ct: ct);

        await RunAsync(new AlarmNs.AntiDisassemblyAlarm.WriteAntiDisassemblyAlarm(
            _connections.CreateCommandDetail(controller),
            new AlarmNs.AntiDisassemblyAlarm.WriteAntiDisassemblyAlarm_Parameter(settings.TamperAlarmEnabled)),
            "WriteAntiDisassemblyAlarm", controller, ct: ct);

        await RunAsync(new AlarmNs.IllegalVerificationAlarm.WriteIllegalVerificationAlarm(
            _connections.CreateCommandDetail(controller),
            new AlarmNs.IllegalVerificationAlarm.WriteIllegalVerificationAlarm_Parameter(
                settings.IllegalVerificationAlarmEnabled, settings.IllegalVerificationTimes)),
            "WriteIllegalVerificationAlarm", controller, ct: ct);

        // Preserva o modo de coação lido (AlarmOption) em vez de fixá-lo em 1.
        var duressMode = settings.DuressMode is >= 1 and <= 3 ? settings.DuressMode : 1;
        await RunAsync(new AlarmNs.AlarmPassword.WriteAlarmPassword(
            _connections.CreateCommandDetail(controller),
            new AlarmNs.AlarmPassword.WriteAlarmPassword_Parameter(
                settings.DuressAlarmEnabled, settings.DuressPassword ?? string.Empty, duressMode)),
            "WriteAlarmPassword", controller, ct: ct);

        // O protocolo aceita até 65535 s de timeout de porta (AllowTime é ushort) — não clampar a 255.
        var allowTime = (ushort)Math.Clamp(settings.OpenDoorTimeoutSeconds, 0, ushort.MaxValue);
        await RunAsync(new AlarmNs.OpenDoorTimeoutAlarm.WriteOpenDoorTimeoutAlarm(
            _connections.CreateCommandDetail(controller),
            new AlarmNs.OpenDoorTimeoutAlarm.WriteOpenDoorTimeoutAlarm_Parameter(
                settings.OpenDoorTimeoutAlarmEnabled, allowTime, false)),
            "WriteOpenDoorTimeoutAlarm", controller, ct: ct);

        await RunAsync(new AlarmNs.LegalVerificationCloseAlarm.WriteLegalVerificationCloseAlarm(
            _connections.CreateCommandDetail(controller),
            new AlarmNs.LegalVerificationCloseAlarm.WriteLegalVerificationCloseAlarm_Parameter(settings.LegalVerificationCloseAlarmEnabled)),
            "WriteLegalVerificationCloseAlarm", controller, ct: ct);
    }

    /// <summary>Fecha os 7 tipos de alarme configuráveis do controlador (bitmap fixo do SDK — ver frmAlarm.cs).</summary>
    public async Task ClearAlarmAsync(Controller controller, CancellationToken ct = default)
    {
        var par = new AlarmNs.CloseAlarm_Parameter([1, 1, 1, 1, 1, 1, 1]);
        var cmd = new AlarmNs.CloseAlarm(_connections.CreateCommandDetail(controller), par);
        await RunAsync(cmd, "CloseAlarm", controller, ct: ct);
    }

    /// <summary>
    /// Baixa as fotos mais recentes de eventos (Classe XI). O SDK grava os arquivos em disco e
    /// os expõe no próprio registro (CardAndImageTransaction.PhotoFile / .PhotoDataBuf) — usamos
    /// esse vínculo direto por registro, em vez de parear por ordem cronológica de arquivo (que
    /// atribui a foto à pessoa errada quando algum registro não tem foto). Registros sem foto
    /// (Photo == 0) são ignorados. AutoWriteReadIndex=false: esta é uma consulta de conveniência,
    /// não deve avançar o ponteiro de "não lidos" e roubar eventos do coletor principal.
    /// </summary>
    public async Task<IReadOnlyList<CapturedEventPhoto>> ReadRecentEventPhotosAsync(Controller controller, int quantity, CancellationToken ct = default)
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "hospitalaccess-event-photos", controller.SerialNumber);
        Directory.CreateDirectory(tempDir);

        var cmdDtl = _connections.CreateCommandDetail(controller);
        cmdDtl.Timeout = Math.Max(controller.TimeoutMs, 30000);
        var par = new ReadTransactionAndImageDatabase_Parameter(quantity, true, tempDir)
        {
            AutoWriteReadIndex = false, // não avançar o ponteiro de leitura do coletor principal
        };
        var cmd = new ReadTransactionAndImageDatabase(cmdDtl, par);

        try
        {
            var result = await RunAsync<ReadTransactionAndImageDatabase_Result>(cmd, "ReadTransactionAndImageDatabase", controller, ct: ct);

            var photos = new List<CapturedEventPhoto>();
            foreach (var record in result.TransactionList)
            {
                if (record is not CardAndImageTransaction img) continue;
                if (img.Photo == 0) continue; // registro sem foto (ex.: abertura por botão)

                var bytes = await LoadPhotoBytesAsync(img, ct);
                if (bytes is null || bytes.Length == 0) continue;

                photos.Add(new CapturedEventPhoto(
                    img.UserCode,
                    FromDeviceWallClock(img.TransactionDate),
                    img.TransactionCode,
                    bytes));
            }

            return photos;
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { /* melhor esforço */ }
        }
    }

    private static async Task<byte[]?> LoadPhotoBytesAsync(CardAndImageTransaction img, CancellationToken ct)
    {
        if (img.PhotoDataBuf is { Length: > 0 }) return img.PhotoDataBuf;
        if (!string.IsNullOrEmpty(img.PhotoFile) && File.Exists(img.PhotoFile))
            return await File.ReadAllBytesAsync(img.PhotoFile, ct);
        return null;
    }

    public async Task<IReadOnlyList<uint>> ReadRegisteredUserCodesAsync(Controller controller, CancellationToken ct = default)
    {
        var cmdDtl = _connections.CreateCommandDetail(controller);
        cmdDtl.Timeout = Math.Max(controller.TimeoutMs, 15000); // banco de pessoas pode ser grande
        var cmd = new ReadPersonDataBase(cmdDtl);
        var result = await RunAsync<ReadPersonDataBase_Result>(cmd, "ReadPersonDataBase", controller, ct: ct);
        return result.PersonList.Select(p => p.UserCode).ToList();
    }

    public async Task<KioskSettingsSnapshot> ReadKioskSettingsAsync(Controller controller, CancellationToken ct = default)
    {
        var language = await RunAsync<ReadDriveLanguage_Result>(
            new ReadDriveLanguage(_connections.CreateCommandDetail(controller)), "ReadDriveLanguage", controller, ct: ct);
        var volume = await RunAsync<ReadDriveVolume_Result>(
            new ReadDriveVolume(_connections.CreateCommandDetail(controller)), "ReadDriveVolume", controller, ct: ct);
        var led = await RunAsync<ReadFaceLEDMode_Result>(
            new ReadFaceLEDMode(_connections.CreateCommandDetail(controller)), "ReadFaceLEDMode", controller, ct: ct);
        var mask = await RunAsync<ReadFaceMouthmufflePar_Result>(
            new ReadFaceMouthmufflePar(_connections.CreateCommandDetail(controller)), "ReadFaceMouthmufflePar", controller, ct: ct);
        var temp = await RunAsync<ReadFaceBodyTemperaturePar_Result>(
            new ReadFaceBodyTemperaturePar(_connections.CreateCommandDetail(controller)), "ReadFaceBodyTemperaturePar", controller, ct: ct);
        var tempAlarm = await RunAsync<ReadFaceBodyTemperatureAlarmPar_Result>(
            new ReadFaceBodyTemperatureAlarmPar(_connections.CreateCommandDetail(controller)), "ReadFaceBodyTemperatureAlarmPar", controller, ct: ct);
        var tempShow = await RunAsync<ReadFaceBodyTemperatureShowPar_Result>(
            new ReadFaceBodyTemperatureShowPar(_connections.CreateCommandDetail(controller)), "ReadFaceBodyTemperatureShowPar", controller, ct: ct);
        var range = await RunAsync<ReadFaceIdentifyRange_Result>(
            new ReadFaceIdentifyRange(_connections.CreateCommandDetail(controller)), "ReadFaceIdentifyRange", controller, ct: ct);
        var liveness = await RunAsync<ReadFaceBioassay_Result>(
            new ReadFaceBioassay(_connections.CreateCommandDetail(controller)), "ReadFaceBioassay", controller, ct: ct);
        var livenessSim = await RunAsync<ReadFaceBioassaySimilarity_Result>(
            new ReadFaceBioassaySimilarity(_connections.CreateCommandDetail(controller)), "ReadFaceBioassaySimilarity", controller, ct: ct);

        return new KioskSettingsSnapshot(
            Language: language.Language,
            Volume: volume.Volume,
            FillLightMode: led.LEDMode,
            MaskDetectionMode: mask.Mouthmuffle,
            TemperatureDetectionMode: temp.BodyTemperaturePar,
            TemperatureAlarmThresholdX10: tempAlarm.AlarmPar,
            TemperatureDisplayMode: tempShow.IsShow,
            FaceIdentifyRange: range.IdentifyRange,
            LivenessDetectionMode: liveness.BioassayType,
            LivenessSimilarity: livenessSim.Similarity);
    }

    public async Task WriteKioskSettingsAsync(Controller controller, KioskSettingsSnapshot settings, CancellationToken ct = default)
    {
        await RunAsync(new WriteDriveLanguage(
            _connections.CreateCommandDetail(controller), new WriteDriveLanguage_Parameter(settings.Language)), "WriteDriveLanguage", controller, ct: ct);
        await RunAsync(new WriteDriveVolume(
            _connections.CreateCommandDetail(controller), new WriteDriveVolume_Parameter(settings.Volume)), "WriteDriveVolume", controller, ct: ct);
        await RunAsync(new WriteFaceLEDMode(
            _connections.CreateCommandDetail(controller), new WriteFaceLEDMode_Parameter(settings.FillLightMode)), "WriteFaceLEDMode", controller, ct: ct);
        await RunAsync(new WriteFaceMouthmufflePar(
            _connections.CreateCommandDetail(controller), new WriteFaceMouthmufflePar_Parameter(settings.MaskDetectionMode)), "WriteFaceMouthmufflePar", controller, ct: ct);
        await RunAsync(new WriteFaceBodyTemperaturePar(
            _connections.CreateCommandDetail(controller), new WriteFaceBodyTemperaturePar_Parameter(settings.TemperatureDetectionMode)), "WriteFaceBodyTemperaturePar", controller, ct: ct);
        await RunAsync(new WriteFaceBodyTemperatureAlarmPar(
            _connections.CreateCommandDetail(controller), new WriteFaceBodyTemperatureAlarmPar_Parameter(settings.TemperatureAlarmThresholdX10)), "WriteFaceBodyTemperatureAlarmPar", controller, ct: ct);
        await RunAsync(new WriteFaceBodyTemperatureShowPar(
            _connections.CreateCommandDetail(controller), new WriteFaceBodyTemperatureShowPar_Parameter(settings.TemperatureDisplayMode)), "WriteFaceBodyTemperatureShowPar", controller, ct: ct);
        await RunAsync(new WriteFaceIdentifyRange(
            _connections.CreateCommandDetail(controller), new WriteFaceIdentifyRange_Parameter(settings.FaceIdentifyRange)), "WriteFaceIdentifyRange", controller, ct: ct);
        await RunAsync(new WriteFaceBioassay(
            _connections.CreateCommandDetail(controller), new WriteFaceBioassay_Parameter(settings.LivenessDetectionMode)), "WriteFaceBioassay", controller, ct: ct);
        await RunAsync(new WriteFaceBioassaySimilarity(
            _connections.CreateCommandDetail(controller), new WriteFaceBioassaySimilarity_Parameter(settings.LivenessSimilarity)), "WriteFaceBioassaySimilarity", controller, ct: ct);
    }

    // ----------------------------------------------------------------------------------
    // Monitoramento em tempo real (BeginWatch). Sem isto o dispositivo NÃO empurra eventos:
    // o push vem desligado de fábrica e não persiste após reboot (protocolo Classe I,
    // "Online Transaction" 0x01 0x0B; o push é a Classe IX). Segue o padrão do demo oficial
    // (FrmMain.buWatch_Click): abre a conexão forçada, adiciona o Door8800RequestHandle para
    // decodificar o push e envia BeginWatch. Não validado contra hardware real (ver README
    // seção 2).
    // ----------------------------------------------------------------------------------

    public async Task StartMonitoringAsync(Controller controller, CancellationToken ct = default)
    {
        var cmdDtl = EnsurePushChannelCore(controller);
        await RunAsync(new BeginWatch(cmdDtl), "BeginWatch", controller, ct: ct);
    }

    /// <summary>
    /// Prepara o canal de push LOCALMENTE (conexão forçada + handler de decodificação + registro
    /// em _monitored) sem enviar BeginWatch — para quando o aparelho já está com o monitoramento
    /// ativo (ReadWatchState) e só precisamos garantir que o canal do nosso lado está pronto.
    /// </summary>
    public void EnsurePushChannel(Controller controller) => EnsurePushChannelCore(controller);

    private INCommandDetail EnsurePushChannelCore(Controller controller)
    {
        var cmdDtl = _connections.CreateCommandDetail(controller);

        // Phone-home: a conexão já existe (foi o aparelho que abriu) — não há o que discar.
        if (controller.ConnectionMode != ControllerConnectionMode.TcpServerClient)
            _allocator.OpenForciblyConnect(cmdDtl.Connector);
        var connector = _allocator.GetConnector(cmdDtl.Connector);
        if (connector is not null)
        {
            connector.OpenForciblyConnect(); // mantém o canal aberto para o push
            connector.RemoveRequestHandle(typeof(Door8800RequestHandle));
            connector.AddRequestHandle(new Door8800RequestHandle(UnpooledByteBufferAllocator.Default, RequestHandleFactory));
        }

        _monitored[controller.SerialNumber] = controller;
        return cmdDtl;
    }

    /// <summary>
    /// Lê o estado do monitoramento em tempo real no aparelho (protocolo Classe I, 0x01 0x0B 0x02:
    /// 0 = desligado, 1 = ligado). Padrão de retorno confirmado no demo oficial
    /// (frmSystem.BtnReadWatchState_Click: <c>cmd.WatchState == 1</c>).
    /// </summary>
    public async Task<bool> IsMonitoringActiveAsync(Controller controller, CancellationToken ct = default)
    {
        var cmd = new ReadWatchState(_connections.CreateCommandDetail(controller));
        await RunAsync(cmd, "ReadWatchState", controller, ct: ct);
        return cmd.WatchState == 1;
    }

    /// <remarks>
    /// Uma sonda por porta de cada vez: quem pede enquanto outra está em andamento recebe o
    /// resultado dela (<see cref="SharedInFlight{TKey, TResult}"/>). Sem isso, os workers da
    /// sincronização enfileiravam sondas na mesma porta morta e ficavam parados esperando a vez
    /// só para serem recusados pelo disjuntor que a primeira acabara de reabrir.
    /// </remarks>
    public Task<bool> ProbeControllerAsync(Controller controller, CancellationToken ct = default) =>
        _probes.RunAsync(controller.Id, () => ProbeOnceAsync(controller, ct), ct);

    private async Task<bool> ProbeOnceAsync(Controller controller, CancellationToken ct)
    {
        // ReadWatchState: só lê, não muda nada no aparelho, e é o comando mais barato medido.
        // Nome de operação próprio para o rastro distinguir a sonda do monitoramento.
        try
        {
            // Dentro do try: porta phone-home sem conexão aberta é recusada já aqui.
            var cmd = new ReadWatchState(_connections.CreateCommandDetail(controller));
            await RunAsync(cmd, "SondaProvaDeVida", controller, ct: ct);
            return true;
        }
        catch (DeviceCommandException)
        {
            // O RunAsync já registrou a falha no disjuntor e no rastro.
            return false;
        }
    }

    /// <summary>Última atividade de push (inclusive keep-alive) recebida deste SN, se houver.</summary>
    public DateTime? GetLastPushActivityUtc(string serialNumber) =>
        _lastPushUtc.TryGetValue(serialNumber, out var ts) ? ts : null;

    /// <summary>Último push de EVENTO (CmdIndex 1–4) deste SN — prova de monitoramento entregando.</summary>
    public DateTime? GetLastEventPushUtc(string serialNumber) =>
        _lastEventPushUtc.TryGetValue(serialNumber, out var ts) ? ts : null;

    public async Task StopMonitoringAsync(Controller controller, CancellationToken ct = default)
    {
        _monitored.TryRemove(controller.SerialNumber, out _);
        var cmdDtl = _connections.CreateCommandDetail(controller);
        try
        {
            await RunAsync(new CloseWatch(cmdDtl), "CloseWatch", controller, ct: ct);
        }
        finally
        {
            var connector = _allocator.GetConnector(cmdDtl.Connector);
            connector?.CloseForciblyConnect();
        }
    }

    /// <summary>
    /// Esquece o estado local de um controlador EXCLUÍDO do cadastro: gate de serialização,
    /// registro de monitoramento, última atividade de push e a conexão persistente. Sem isto,
    /// gates/conexões de aparelhos removidos ficavam vivos no singleton para sempre.
    /// (Não envia CloseWatch: o aparelho pode nem estar acessível — apenas limpeza local.)
    /// </summary>
    public void ForgetController(Controller controller)
    {
        // Remove SEM Dispose: um comando em voo ainda segura o gate e o Release() num semáforo
        // disposado lançaria ObjectDisposedException. Sem AvailableWaitHandle o SemaphoreSlim não
        // tem recurso não gerenciado — órfão, é coletado pelo GC quando o comando terminar.
        _controllerGates.TryRemove(controller.Id, out _);
        _circuitBreakers.TryRemove(controller.Id, out _);
        _monitored.TryRemove(controller.SerialNumber, out _);
        _lastPushUtc.TryRemove(controller.SerialNumber, out _);
        _lastEventPushUtc.TryRemove(controller.SerialNumber, out _);

        try
        {
            var cmdDtl = _connections.CreateCommandDetail(controller);
            var connector = _allocator.GetConnector(cmdDtl.Connector);
            connector?.CloseForciblyConnect();
        }
        catch
        {
            // Senha indecifrável ou detalhe inválido não podem impedir a limpeza local.
        }
    }

    /// <summary>
    /// Fábrica de tipos de registro para o Door8800RequestHandle decodificar o push, idêntica ao
    /// demo oficial (FrmMain.RequestHandleFactory): cmdIndex 1-4 usam a tabela do facial, 0x22 é
    /// keep-alive e 0xA0 é o teste de conexão.
    /// </summary>
    private static AbstractTransaction? RequestHandleFactory(string sn, byte cmdIndex, byte cmdPar)
    {
        if (cmdIndex is >= 1 and <= 4)
            return ReadTransactionDatabaseByIndex.NewTransactionTable[cmdIndex]();
        if (cmdIndex == 0x22)
            return new DoNetDrive.Protocol.Door.Door8800.Data.Transaction.KeepaliveTransaction();
        if (cmdIndex == 0xA0)
            return new DoNetDrive.Protocol.Door.Door8800.Data.Transaction.ConnectMessageTransaction();
        return null;
    }

    /// <summary>
    /// Evento em tempo real empurrado pelo controlador. O push chega como Door8800Transaction
    /// (envelope com CmdIndex/SN); o registro concreto fica em <c>.EventData</c> — confirmado no
    /// demo oficial (ConnectorAllocatorTestClass/ FrmMain: <c>fcTrn.EventData</c>). CmdIndex:
    /// 1 = autenticação (CardTransaction), 2 = sensor de porta, 3 = log de sistema (inclui os
    /// alarmes, protocolo §9.4), 4 = temperatura, 0x22 = keep-alive, 0xA0 = teste de conexão.
    /// </summary>
    private void OnTransactionMessage(INConnectorDetail connectorDetail, INData eventData)
    {
        if (eventData is not Door8800Transaction transaction) return;

        // Conexão phone-home recusada (SN ativo em outro IP): nada dela é aproveitado — nem
        // presença, nem evento de acesso, que iria parar no log de auditoria.
        var viaPhoneHome = connectorDetail is TCPServerClientDetail;
        if (connectorDetail is TCPServerClientDetail serverClient && !OnPhoneHomeMessage(serverClient, transaction))
            return;

        // Qualquer push (evento, keep-alive 0x22, teste 0xA0) prova que o aparelho está vivo —
        // alimenta a sonda de presença. Só push de EVENTO (1–4) prova monitoramento ativo.
        _lastPushUtc[transaction.SN] = DateTime.UtcNow;
        if (transaction.CmdIndex is >= 1 and <= 4)
            _lastEventPushUtc[transaction.SN] = DateTime.UtcNow;

        // Mantém a conexão aberta ao receber push (padrão do demo).
        var connector = _allocator.GetConnector(connectorDetail);
        if (connector is not null && !connector.IsForciblyConnect())
            connector.OpenForciblyConnect();


        var inner = transaction.EventData;

        switch (transaction.CmdIndex)
        {
            case 1: // registro de autenticação (cartão/face/QR)
                if (inner is CardTransaction card)
                    EmitAccessEvent(transaction.SN, card, viaPhoneHome);
                break;

            case 3: // log de sistema — inclui os alarmes (protocolo §9.4)
                if (inner is SystemTransaction system)
                    EmitAlarmFromSystemLog(transaction.SN, system, viaPhoneHome);
                break;

            case 0xA0: // teste de conexão: responder com SendConnectTestResponse para o device nos considerar online
                // Na conexão phone-home a resposta já saiu em OnPhoneHomeMessage, pela própria conexão.
                if (!viaPhoneHome) RespondConnectTest(transaction.SN);
                break;

            // CmdIndex 2 (sensor de porta) e 4 (temperatura) e 0x22 (keep-alive) não geram
            // eventos de negócio hoje — o keep-alive já mantém a conexão viva acima.
        }
    }

    private void EmitAccessEvent(string serialNumber, CardTransaction card, bool viaPhoneHome) =>
        AccessEventReceived?.Invoke(this, BuildAccessEvent(serialNumber, card, viaPhoneHome));

    private DeviceAccessEvent BuildAccessEvent(string serialNumber, CardTransaction card, bool viaPhoneHome = false) => new()
    {
        ControllerSerialNumber = serialNumber,
        ViaPhoneHome = viaPhoneHome,
        TimestampUtc = FromDeviceWallClock(card.TransactionDate),
        UserCode = card.UserCode,
        RecordSerialNumber = card.RecordSerialNumber,
        Method = card.TransactionCode switch
        {
            3 => AccessMethod.Face,
            1 => AccessMethod.QrCode, // QR de visitante é apresentado ao leitor como "cartão"
            _ => AccessMethod.Card,
        },
        RawEventCode = card.TransactionCode,
        Direction = card.Accesstype,
        Granted = TransactionCodeClassifier.IsAccessGranted(card.TransactionCode),
    };

    private void EmitAlarmFromSystemLog(string serialNumber, SystemTransaction system, bool viaPhoneHome)
    {
        var raw = system.TransactionCode;
        if (!TransactionCodeClassifier.TryMapSystemAlarm(raw, out var kind, out var cleared))
            return; // outros logs de sistema (unlock por software, energia etc.) não são alarmes

        AlarmEventReceived?.Invoke(this, new DeviceAlarmEvent
        {
            ControllerSerialNumber = serialNumber,
            ViaPhoneHome = viaPhoneHome,
            TimestampUtc = FromDeviceWallClock(system.TransactionDate),
            Kind = kind,
            RawEventCode = raw,
            Cleared = cleared,
        });
    }

    private void RespondConnectTest(string serialNumber)
    {
        if (!_monitored.TryGetValue(serialNumber, out var controller)) return;
        var cmd = new SendConnectTestResponse(_connections.CreateCommandDetail(controller));
        // fire-and-forget: não bloquear a thread de IO do push
        _ = _allocator.AddCommandAsync(cmd)
            .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    // ----------------------------------------------------------------------------------
    // Phone-home: o APARELHO disca para o nosso servidor TCP (modo cliente "TCP Client" do
    // protocolo, 0x01 0x30). Com DHCP o IP do aparelho muda a cada reinício (MAC aleatório);
    // aqui ele deixa de importar: o aparelho se identifica pelo SN no primeiro pacote e o
    // comando volta pela própria conexão. Segue o modo "TCP Server" do demo oficial
    // (FrmMain.BeginTCPServer / MAllocator_ClientOnline / SendCallblack). Não validado contra
    // hardware real.
    // ----------------------------------------------------------------------------------

    public bool IsPhoneHomeServerRunning => _phoneHomeServerRunning;

    public PhoneHomeSession? GetPhoneHomeSession(string serialNumber) => _phoneHome.Get(serialNumber);

    public event EventHandler<PhoneHomeContact>? PhoneHomeContactReceived;

    public async Task<bool> StartPhoneHomeServerAsync(string listenAddress, int port, TimeSpan idleTimeout, CancellationToken ct = default)
    {
        if (_phoneHomeServerRunning) return true;
        _phoneHomeTakeoverGuard = TimeSpan.FromSeconds(Math.Min(60, idleTimeout.TotalSeconds));

        // O SDK confirma o bind por evento (ConnectorConnectedEvent/ConnectorErrorEvent do tipo TCPServer).
        var bind = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _phoneHomeBind = bind;
        try
        {
            _allocator.OpenConnector(new TCPServerDetail(listenAddress, port));
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Phone-home: não foi possível abrir o servidor TCP em {Addr}:{Port}.", listenAddress, port);
            return false;
        }

        var done = await Task.WhenAny(bind.Task, Task.Delay(TimeSpan.FromSeconds(10), ct));
        _phoneHomeServerRunning = done == bind.Task && bind.Task.Result;
        if (!_phoneHomeServerRunning) return false;

        _ = Task.Run(() => SweepIdlePhoneHomeAsync(idleTimeout, _phoneHomeSweep.Token));
        return true;
    }

    private void OnConnectorConnected(object? sender, INConnectorDetail detail)
    {
        var type = detail.GetTypeName();
        if (type == ConnectorType.TCPServer)
        {
            _phoneHomeBind?.TrySetResult(true);
        }
        else if (type == ConnectorType.TCPServerClient)
        {
            // Nesta versão do SDK (Core 2.9) a conexão aceita chega por AQUI, não por ClientOnline
            // (verificado: ClientOnline não dispara) — mesmo caminho do demo, que liga os handlers
            // no ConnectorConnectedEvent.
            var connector = sender as INConnector ?? _allocator.GetConnector(detail);
            if (connector is not null) AttachPhoneHomeHandler(connector, detail.GetKey());
        }
    }

    private void OnConnectorError(object? sender, INConnectorDetail detail)
    {
        if (detail.GetTypeName() == ConnectorType.TCPServer) _phoneHomeBind?.TrySetResult(false);
    }

    private void OnConnectorClosed(object? sender, INConnectorDetail detail)
    {
        var type = detail.GetTypeName();
        if (type == ConnectorType.TCPServer)
        {
            _phoneHomeBind?.TrySetResult(false);
            if (_phoneHomeServerRunning)
                _logger.LogError("Phone-home: o servidor TCP foi fechado — os aparelhos nesse modo ficam sem comunicação até o serviço reiniciar.");
            _phoneHomeServerRunning = false;
        }
        else if (type == ConnectorType.TCPServerClient)
        {
            ForgetPhoneHomeConnection(detail.GetKey());
        }
    }

    private void OnPhoneHomeClientOnline(object? sender, ServerEventArgs e)
    {
        // Mantido para versões do SDK que disparem ClientOnline (o demo trata os dois eventos).
        if (sender is INConnector connector && connector.GetConnectorType() == ConnectorType.TCPServerClient)
            AttachPhoneHomeHandler(connector, e.ClientKey);
    }

    private void AttachPhoneHomeHandler(INConnector connector, string connectionKey)
    {
        // Sem o handler, os pacotes do aparelho (keep-alive, eventos) não são decodificados e ele
        // nunca se identifica. Remove antes: adicionar duas vezes duplicaria cada evento.
        connector.RemoveRequestHandle(typeof(Door8800RequestHandle));
        connector.AddRequestHandle(new Door8800RequestHandle(UnpooledByteBufferAllocator.Default, RequestHandleFactory));
        _logger.LogInformation("Phone-home: conexão recebida ({Key}) — aguardando o aparelho se identificar.", connectionKey);
    }

    private void OnPhoneHomeClientOffline(object? sender, ServerEventArgs e)
    {
        if (sender is INConnector connector && connector.GetConnectorType() == ConnectorType.TCPServerClient)
            ForgetPhoneHomeConnection(connector.GetKey());
    }

    private void ForgetPhoneHomeConnection(string connectionKey)
    {
        foreach (var sn in _phoneHome.RemoveByConnection(connectionKey))
            _logger.LogWarning("Phone-home: o aparelho SN {Sn} desconectou.", sn);
    }

    /// <summary>Registra a conexão do aparelho e responde ao keep-alive. Devolve false se a mensagem foi recusada.</summary>
    private bool OnPhoneHomeMessage(TCPServerClientDetail detail, Door8800Transaction transaction)
    {
        var key = detail.GetKey();
        var remoteIp = detail.Remote.Addr;
        var now = DateTime.UtcNow;

        // Trava contra sequestro: qualquer máquina na rede dos aparelhos pode conectar e dizer um
        // SN (está na etiqueta) — e passaria a receber os comandos da porta, inclusive as fotos de
        // face. Enquanto o SN estiver ATIVO numa conexão de outro IP, a nova é recusada. Aparelho
        // que reiniciou e pegou IP novo do DHCP é aceito assim que a conexão antiga silenciar.
        var current = _phoneHome.Get(transaction.SN);
        if (current is not null && current.ConnectionKey != key && current.RemoteIp != remoteIp
            && now - current.LastSeenUtc < _phoneHomeTakeoverGuard)
        {
            _logger.LogWarning(
                "Phone-home: conexão de {NewIp} alegando ser o SN {Sn} RECUSADA — esse SN está ativo agora a partir de {Ip}. " +
                "Se for o próprio aparelho com IP novo, ele será aceito em até {Guard}s; se não, há algo na rede dos aparelhos se passando por ele.",
                remoteIp, transaction.SN, current.RemoteIp, (int)_phoneHomeTakeoverGuard.TotalSeconds);
            ClosePhoneHomeConnection(key);
            return false;
        }

        var previous = _phoneHome.Touch(transaction.SN, key, remoteIp, now);

        // Keep-alive e teste de conexão pedem resposta, senão o aparelho considera o servidor
        // fora e reconecta (demo oficial responde aos dois).
        if (transaction.CmdIndex is 0x22 or 0xA0)
        {
            var reply = new SendConnectTestResponse(_connections.CreatePhoneHomeReplyDetail(key, transaction.SN));
            _ = _allocator.AddCommandAsync(reply)
                .ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }

        var newConnection = previous is null || previous.ConnectionKey != key;
        if (!newConnection && previous!.RemoteIp == remoteIp) return true;

        // O aparelho reconectou: a conexão antiga (meio-aberta após queda) não serve mais.
        if (previous is not null && previous.ConnectionKey != key)
            ClosePhoneHomeConnection(previous.ConnectionKey);

        _logger.LogInformation("Phone-home: aparelho SN {Sn} conectado a partir de {Ip}.", transaction.SN, remoteIp);
        PhoneHomeContactReceived?.Invoke(this, new PhoneHomeContact(transaction.SN, remoteIp, newConnection));
        return true;
    }

    /// <summary>
    /// Fecha uma conexão aceita pela chave. CloseConnector com um detalhe recriado a partir da
    /// chave NÃO acha o canal nesta versão do SDK (verificado: a conexão continuava aberta) —
    /// por isso busca o canal pela chave e fecha o socket dele.
    /// </summary>
    private void ClosePhoneHomeConnection(string connectionKey)
    {
        var connector = _allocator.GetConnector(connectionKey);
        if (connector is null) return;
        _ = connector.CloseAsync().ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task SweepIdlePhoneHomeAsync(TimeSpan idleTimeout, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(15));
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                foreach (var session in _phoneHome.Idle(DateTime.UtcNow, idleTimeout))
                {
                    _logger.LogWarning(
                        "Phone-home: o aparelho SN {Sn} ({Ip}) está sem enviar nada há mais de {Idle}s — derrubando a conexão para ele reconectar.",
                        session.SerialNumber, session.RemoteIp, (int)idleTimeout.TotalSeconds);
                    _phoneHome.RemoveByConnection(session.ConnectionKey);
                    ClosePhoneHomeConnection(session.ConnectionKey);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // desligamento
        }
    }

    public async Task<int> ConfigurePhoneHomeClientAsync(Controller controller, string serverIp, int serverPort, int keepaliveSeconds, CancellationToken ct = default)
    {
        // Ordem: o que não mexe na rede primeiro. Se o aparelho reiniciar a interface ao gravar
        // o bloco de rede, keep-alive e modo cliente já estão salvos e ele disca sozinho na volta.
        await RunAsync(new WriteKeepAliveInterval(_connections.CreateCommandDetail(controller),
            new WriteKeepAliveInterval_Parameter((ushort)Math.Clamp(keepaliveSeconds, 5, 3600))),
            "WriteKeepAliveInterval", controller, ct: ct);

        await RunAsync(new WriteClientWorkMode(_connections.CreateCommandDetail(controller),
            new WriteClientWorkMode_Parameter(2)), "WriteClientWorkMode", controller, ct: ct);

        // IP/porta do servidor ficam no bloco de rede; o IP/DHCP do PRÓPRIO aparelho é mantido
        // como está — trocar isso é um passo separado, depois que a conexão phone-home provar
        // que funciona. ServerAddr (domínio) vazio: se preenchido, o aparelho o resolveria e
        // sobrescreveria o IP do servidor.
        var network = await ReadNetworkSettingsAsync(controller, ct);
        await WriteNetworkSettingsAsync(controller,
            network with { ServerIp = serverIp, ServerPort = serverPort, ServerAddr = string.Empty }, ct);

        // Só um empurrão: quem prova a configuração é a conexão chegar ao servidor.
        try
        {
            var connect = await RunAsync<RequireConnectServer_Result>(
                new RequireConnectServer(_connections.CreateCommandDetail(controller)), "RequireConnectServer", controller, ct: ct);
            return connect.ResultStatus;
        }
        catch (DeviceCommandException ex)
        {
            _logger.LogInformation(ex, "Phone-home: o pedido de conexão imediata ao {Controller} não teve resposta — ele deve discar sozinho no próximo ciclo.", controller.Name);
            return 0;
        }
    }

    public async Task DisablePhoneHomeClientAsync(Controller controller, CancellationToken ct = default)
    {
        await RunAsync(new WriteClientWorkMode(_connections.CreateCommandDetail(controller),
            new WriteClientWorkMode_Parameter(0)), "WriteClientWorkMode", controller, ct: ct);
    }

    public async Task<PhoneHomeClientStatus> ReadPhoneHomeClientStatusAsync(Controller controller, CancellationToken ct = default)
    {
        var result = await RunAsync<ReadClientStatus_Result>(
            new ReadClientStatus(_connections.CreateCommandDetail(controller)), "ReadClientStatus", controller, ct: ct);
        // O horário do último keep-alive vem no relógio local do aparelho; DateTime.MinValue = nunca.
        DateTime? lastKeepalive = result.LastKeepaliveTime.Year > 2000 ? FromDeviceWallClock(result.LastKeepaliveTime) : null;
        return new PhoneHomeClientStatus(result.ClientModel, result.ServerIP ?? string.Empty, lastKeepalive, result.ConnectStatus);
    }

    public void Dispose()
    {
        _phoneHomeSweep.Cancel();
        _phoneHomeSweep.Dispose();
        _allocator.TransactionMessage -= OnTransactionMessage;
        _allocator.ClientOnline -= OnPhoneHomeClientOnline;
        _allocator.ClientOffline -= OnPhoneHomeClientOffline;
        _allocator.ConnectorConnectedEvent -= OnConnectorConnected;
        _allocator.ConnectorClosedEvent -= OnConnectorClosed;
        _allocator.ConnectorErrorEvent -= OnConnectorError;
        _allocator.Dispose();
    }
}
