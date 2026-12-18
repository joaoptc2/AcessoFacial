using HospitalAccess.Domain.Entities;

namespace HospitalAccess.Gateway;

/// <summary>
/// Contrato que a aplicação usa para falar com os controladores.
/// A implementação concreta (DoNetDriveGateway) é o ÚNICO ponto que toca o SDK/hardware.
/// Tudo é assíncrono e por-controlador.
/// </summary>
public interface IDeviceGateway
{
    /// <summary>Prova de conceito: lê o SN de um controlador (primeiro alvo de implementação).</summary>
    Task<string> ReadSerialNumberAsync(Controller controller, CancellationToken ct = default);

    /// <summary>
    /// Cadastra/atualiza um usuário com foto de face em um controlador.
    /// A imagem já deve vir convertida (480x640, &lt;=120KB) OU o gateway converte internamente.
    /// </summary>
    /// <param name="timeGroup">Grade de horário NESTA porta (1-64), vinda da permissão.</param>
    Task<AddFaceResult> AddPersonWithFaceAsync(Controller controller, User user, byte[] faceJpg, int timeGroup, CancellationToken ct = default);

    /// <summary>
    /// Cadastra/atualiza uma pessoa SEM face (só código + validade nativa + grupo de horário) —
    /// usada para visitantes identificados apenas por QR. O controlador valida o vencimento
    /// offline (Person.Expiry).
    /// </summary>
    /// <param name="timeGroup">
    /// Grade de horário NESTA porta (1-64). Vem da permissão do usuário no controlador, e não do
    /// cadastro global: é o que permite horários diferentes por porta.
    /// </param>
    Task AddPersonWithoutFaceAsync(Controller controller, User user, int timeGroup, CancellationToken ct = default);

    /// <summary>Remove um usuário de um controlador.</summary>
    Task DeletePersonAsync(Controller controller, uint userCode, CancellationToken ct = default);

    /// <summary>Apaga TODAS as pessoas cadastradas no controlador (usado no resincronizar forçado).</summary>
    Task ClearAllPersonsAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Dispara o alarme de incêndio no controlador (protocolo §5) — acionamento de emergência.</summary>
    Task TriggerFireAlarmAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Reinicia o controlador agora (comando RequireRestart do SDK).</summary>
    Task RebootAsync(Controller controller, CancellationToken ct = default);

    /// <summary>
    /// Drena os registros de autenticação armazenados no controlador (Classe VIII) ainda não
    /// coletados, avançando o ponteiro de leitura — recupera eventos ocorridos com o servidor
    /// offline. A deduplicação fica a cargo de quem persiste.
    /// </summary>
    Task<IReadOnlyList<DeviceAccessEvent>> CollectAccessRecordsAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Abre a porta remotamente (pulso — volta a fechar após o tempo de liberação configurado).</summary>
    Task OpenDoorAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Fecha a porta remotamente (encerra o modo "sempre aberto", se ativo).</summary>
    Task CloseDoorAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Mantém a porta aberta (modo "sempre aberto") até um comando de fechar ou trancar.</summary>
    Task HoldDoorOpenAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Tranca a porta — bloqueia inclusive aberturas por credencial válida até destrancar.</summary>
    Task LockDoorAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Destranca a porta (reverte LockDoorAsync), voltando à operação normal.</summary>
    Task UnlockDoorAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Lê a configuração de rede atual do controlador (Classe I / TCPSetting).</summary>
    Task<ControllerNetworkInfo> ReadNetworkSettingsAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Reconfigura a rede do controlador remotamente. Cuidado: IP errado torna o controlador inacessível até acesso físico.</summary>
    Task WriteNetworkSettingsAsync(Controller controller, ControllerNetworkInfo info, CancellationToken ct = default);

    /// <summary>
    /// Varredura por broadcast UDP para descobrir controladores na rede local (Apêndices 3/5).
    /// Não validado contra hardware real neste ambiente — ver README.
    /// </summary>
    Task<IReadOnlyList<DiscoveredController>> DiscoverControllersAsync(int udpPort, TimeSpan scanDuration, CancellationToken ct = default);

    /// <summary>Lê o relógio atual do controlador (Classe II).</summary>
    Task<DateTime> ReadControllerTimeAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Sincroniza o relógio do controlador com o horário deste servidor.</summary>
    Task SyncControllerTimeAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Substitui todos os feriados do controlador (Classe V) pela lista informada.</summary>
    Task SyncHolidaysAsync(Controller controller, IReadOnlyList<HolidayEntry> holidays, CancellationToken ct = default);

    /// <summary>Substitui os 64 grupos de horário do controlador (Classe VI) pela definição informada.</summary>
    Task SyncTimeGroupsAsync(Controller controller, IReadOnlyList<TimeGroupEntry> groups, CancellationToken ct = default);

    /// <summary>Lê a configuração atual dos alarmes de hardware (Classe IIII).</summary>
    Task<AlarmSettingsSnapshot> ReadAlarmSettingsAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Grava a configuração dos alarmes de hardware.</summary>
    Task WriteAlarmSettingsAsync(Controller controller, AlarmSettingsSnapshot settings, CancellationToken ct = default);

    /// <summary>Silencia/encerra alarmes ativos no controlador.</summary>
    Task ClearAlarmAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Baixa as fotos mais recentes capturadas em eventos de acesso (Classe XI).</summary>
    Task<IReadOnlyList<CapturedEventPhoto>> ReadRecentEventPhotosAsync(Controller controller, int quantity, CancellationToken ct = default);

    /// <summary>Lê os códigos de usuário efetivamente cadastrados no controlador (Classe VII), para auditoria/detecção de divergência.</summary>
    Task<IReadOnlyList<uint>> ReadRegisteredUserCodesAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Lê os ajustes locais do quiosque (idioma, volume, luz, máscara, temperatura etc.).</summary>
    Task<KioskSettingsSnapshot> ReadKioskSettingsAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Grava os ajustes locais do quiosque.</summary>
    Task WriteKioskSettingsAsync(Controller controller, KioskSettingsSnapshot settings, CancellationToken ct = default);

    /// <summary>
    /// Habilita o monitoramento em tempo real (BeginWatch / Online Transaction) neste controlador
    /// e mantém a conexão aberta para receber o push de eventos de acesso e alarme. Deve ser
    /// (re)chamado na subida do serviço e periodicamente, já que o dispositivo NÃO persiste o
    /// estado de monitoramento após reboot (protocolo Classe I, 0x01 0x0B; o push é a Classe IX).
    /// Não validado contra hardware real.
    /// </summary>
    Task StartMonitoringAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Desativa o monitoramento em tempo real (CloseWatch) e libera a conexão persistente.</summary>
    Task StopMonitoringAsync(Controller controller, CancellationToken ct = default);

    /// <summary>
    /// Lê no aparelho se o monitoramento em tempo real está ligado (Classe I, 0x01 0x0B 0x02) —
    /// permite ao ciclo de re-arme evitar um BeginWatch redundante.
    /// </summary>
    Task<bool> IsMonitoringActiveAsync(Controller controller, CancellationToken ct = default);

    /// <summary>
    /// Prepara localmente o canal de push (conexão persistente + handler) SEM comando ao
    /// aparelho — para quando o monitoramento já está ativo no dispositivo.
    /// </summary>
    void EnsurePushChannel(Controller controller);

    /// <summary>
    /// Última atividade de push recebida deste SN (qualquer mensagem, inclusive keep-alive),
    /// ou null se nada chegou desde a subida do serviço. Aparelho com push recente está
    /// comprovadamente vivo — os ciclos periódicos usam isto para não gerar tráfego à toa.
    /// </summary>
    DateTime? GetLastPushActivityUtc(string serialNumber);

    /// <summary>
    /// Último push de EVENTO (CmdIndex 1–4) deste SN — prova que o monitoramento está de fato
    /// entregando (o keep-alive 0x22 fica de fora: é do phone-home, independente do watch).
    /// Usado pelo gate do re-arme de monitoramento.
    /// </summary>
    DateTime? GetLastEventPushUtc(string serialNumber);

    /// <summary>
    /// Se o disjuntor de comandos deste controlador está aberto (falhas consecutivas de
    /// protocolo → cooldown que protege o aparelho degradado), devolve até quando (UTC);
    /// senão null. O painel usa para explicar "rede OK, protocolo em espera".
    /// </summary>
    DateTime? GetCircuitOpenUntilUtc(Guid controllerId);

    /// <summary>
    /// A porta respondeu com sucesso desde a sua última falha de protocolo? Porta que nunca
    /// falhou conta como viva. Falso também na meia-abertura do disjuntor — quando ele já não
    /// está aberto, mas a porta ainda não provou nada. Use antes de mandar trabalho pesado
    /// (cadastro com face): a sonda da meia-abertura deve ser um comando barato.
    /// </summary>
    bool IsControllerHealthy(Guid controllerId);

    /// <summary>
    /// Sonda barata (uma leitura de estado, ~150 ms numa porta saudável) que serve de prova de
    /// vida: sucesso fecha o disjuntor, falha conta como falha — inclusive reabrindo-o na
    /// meia-abertura. Devolve se a porta respondeu. Existe para que um cadastro com face não
    /// precise ser a sonda de uma porta duvidosa, e para não depender do monitoramento: porta
    /// com push de evento recente é pulada por ele e ficaria sem nenhum comando que a reabilitasse.
    /// </summary>
    Task<bool> ProbeControllerAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Limpa o estado local (gate, monitoramento, push, conexão) de um controlador excluído do cadastro.</summary>
    void ForgetController(Controller controller);

    /// <summary>
    /// Abre o servidor TCP que recebe as conexões dos aparelhos no modo "aparelho chama o
    /// servidor". Devolve se a porta foi aberta. Conexões que ficarem sem nenhum pacote por mais
    /// de <paramref name="idleTimeout"/> são derrubadas (conexão meio-aberta após queda de rede).
    /// </summary>
    Task<bool> StartPhoneHomeServerAsync(string listenAddress, int port, TimeSpan idleTimeout, CancellationToken ct = default);

    /// <summary>O servidor phone-home está aberto e escutando?</summary>
    bool IsPhoneHomeServerRunning { get; }

    /// <summary>Conexão phone-home aberta agora por este SN, ou null.</summary>
    Connections.PhoneHomeSession? GetPhoneHomeSession(string serialNumber);

    /// <summary>
    /// Configura o aparelho, pelo canal que já funciona, para discar para o servidor: grava o
    /// IP/porta do servidor na rede (sem mexer em IP/DHCP do próprio aparelho), o intervalo de
    /// keep-alive e o modo cliente TCP, e pede a conexão imediata. Devolve o código do pedido de
    /// conexão (1 = conectou; ver <c>RequireConnectServer_Result</c>).
    /// </summary>
    Task<int> ConfigurePhoneHomeClientAsync(Controller controller, string serverIp, int serverPort, int keepaliveSeconds, CancellationToken ct = default);

    /// <summary>Desliga o modo cliente do aparelho (ele volta a só esperar que o servidor disque).</summary>
    Task DisablePhoneHomeClientAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Estado do modo cliente como o aparelho reporta (modo, servidor, último keep-alive, conectado?).</summary>
    Task<PhoneHomeClientStatus> ReadPhoneHomeClientStatusAsync(Controller controller, CancellationToken ct = default);

    /// <summary>Um aparelho abriu conexão (ou mudou de IP) no servidor phone-home.</summary>
    event EventHandler<PhoneHomeContact> PhoneHomeContactReceived;

    /// <summary>
    /// Evento de acesso em tempo real empurrado por um controlador.
    /// A implementação assina os eventos do SDK e dispara este callback.
    /// </summary>
    event EventHandler<DeviceAccessEvent> AccessEventReceived;

    /// <summary>Evento de alarme de hardware em tempo real empurrado por um controlador.</summary>
    event EventHandler<DeviceAlarmEvent> AlarmEventReceived;
}

/// <summary>
/// Erro de execução de um comando no controlador (timeout, cancelamento, falha de autenticação
/// ou comando não confirmado pelo dispositivo). Lançado quando o SDK não confirma o sucesso —
/// substitui o antigo "sucesso silencioso" em que uma escrita que falhou passava como concluída.
/// </summary>
public sealed class DeviceCommandException : Exception
{
    public DeviceCommandException(string message, Exception? inner = null) : base(message, inner) { }
}

/// <summary>Evento de alarme normalizado, traduzido do registro de sistema (Classe VIII/IX) do protocolo.</summary>
public sealed class DeviceAlarmEvent
{
    public required string ControllerSerialNumber { get; init; }
    /// <summary>Chegou por conexão phone-home — ver <see cref="DeviceAccessEvent.ViaPhoneHome"/>.</summary>
    public bool ViaPhoneHome { get; init; }
    public DateTime TimestampUtc { get; init; }
    public Domain.Enums.AlarmKind Kind { get; init; }
    public int RawEventCode { get; init; }
    public bool Cleared { get; init; }
}

/// <summary>Resultado do cadastro de face, mapeando os códigos de retorno do protocolo.</summary>
/// <param name="ConflictUserCode">Quando Code = Duplicate, o código do usuário já existente cuja face colidiu.</param>
public sealed record AddFaceResult(bool Success, FaceUploadCode Code, string? Message, uint? ConflictUserCode = null);

/// <summary>Códigos de retorno do upload de foto/feature code (Classe 11 / verificação CRC32).</summary>
public enum FaceUploadCode
{
    Ok = 1,
    FeatureCodeUnidentifiable = 2, // 2 -- feature code can not be identified
    NoFaceInPhoto = 3,             // 3 -- personnel photo can not be identified
    Duplicate = 4,                 // 4 -- duplicate personnel photo or feature code
    CrcFailure = 0,                // 0 -- check failure (CRC32 inconsistente)
    UserNotFound = -1,             // handle 0 = usuário inexistente / operação recusada

    /// <summary>
    /// A foto guardada não pôde sequer ser convertida para o formato do aparelho (arquivo
    /// corrompido, formato não suportado, ou impossível de comprimir até o teto). É falha do
    /// DADO, não da rede: nenhuma tentativa futura com o mesmo arquivo vai funcionar. Antes essa
    /// exceção escapava do gateway e era classificada como transitória, então a mesma foto
    /// quebrada era reenviada a cada varredura, para sempre.
    /// </summary>
    InvalidImage = -2
}
