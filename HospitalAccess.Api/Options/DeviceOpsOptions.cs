namespace HospitalAccess.Api.Options;

// Opções operacionais dos serviços que conversam com os controladores. Todos os defaults
// reproduzem o comportamento anterior (valores que antes eram constantes hardcoded) — um
// appsettings vazio não muda nada; ver appsettings.example.json para o racional de cada chave.

/// <summary>Retry automático de sincronização (backoff exponencial por porta).</summary>
public sealed class SyncRetryOptions
{
    public const string SectionName = "Sync";

    /// <summary>Intervalo da varredura que reenfileira sincronizações elegíveis (segundos).</summary>
    public int ScanIntervalSeconds { get; set; } = 120;

    /// <summary>Base do backoff exponencial (minutos): 1ª falha re-tenta após este tempo.</summary>
    public double BackoffBaseMinutes { get; set; } = 2;

    /// <summary>Fator multiplicativo do backoff a cada falha consecutiva.</summary>
    public double BackoffFactor { get; set; } = 2;

    /// <summary>Teto do backoff (minutos): falhas transitórias persistentes assentam neste ritmo.</summary>
    public double BackoffCapMinutes { get; set; } = 60;

    /// <summary>
    /// Reenvios NO FIO (SDK) por upload de face. O SDK re-emite cada comando este número de
    /// vezes antes de reportar falha; com o backoff da aplicação cuidando dos retries, 1 evita
    /// pagar o payload de ~120 KB em triplicata a cada falha (o default 3 do SDK permanece para
    /// os comandos leves).
    /// </summary>
    public int FaceUploadWireRetries { get; set; } = 1;
}

/// <summary>Fila de sincronização com o hardware.</summary>
public sealed class SyncQueueOptions
{
    public const string SectionName = "SyncQueue";

    /// <summary>Workers paralelos (a serialização real é por controlador, no gateway).</summary>
    public int WorkerCount { get; set; } = 8;
}

/// <summary>Manutenção do monitoramento em tempo real (BeginWatch).</summary>
public sealed class MonitoringOptions
{
    public const string SectionName = "Monitoring";

    /// <summary>Intervalo do ciclo de re-arme (minutos).</summary>
    public int RearmIntervalMinutes { get; set; } = 5;

    /// <summary>
    /// Janela de "push saudável" (minutos): controlador com atividade de push (evento ou
    /// keepalive) dentro dela é pulado no re-arme — zero tráfego em regime permanente.
    /// </summary>
    public int PushIdleThresholdMinutes { get; set; } = 10;
}

/// <summary>Coleta de retaguarda dos registros offline.</summary>
public sealed class OfflineCollectionOptions
{
    public const string SectionName = "OfflineCollection";

    /// <summary>Intervalo entre varreduras (minutos). Em redes carregadas, 60 é recomendado.</summary>
    public int IntervalMinutes { get; set; } = 15;

    /// <summary>
    /// Pular controladores com push recente (janela de <see cref="MonitoringOptions.PushIdleThresholdMinutes"/>).
    /// Default OFF: só ligar após validar em hardware que o push avança o ponteiro de leitura
    /// do aparelho — caso contrário registros podem ficar sem coleta.
    /// A primeira varredura após o boot é sempre completa (recupera o backlog).
    /// </summary>
    public bool SkipWhenPushHealthy { get; set; }
}

/// <summary>
/// Modo "aparelho chama o servidor" (phone-home TCP). Desligado por padrão: com Enabled=false o
/// servidor não abre a porta e os aparelhos seguem no modo em que o servidor disca para eles.
/// </summary>
public sealed class PhoneHomeOptions
{
    public const string SectionName = "PhoneHome";

    public bool Enabled { get; set; }

    /// <summary>Endereço local em que o servidor escuta (0.0.0.0 = todas as interfaces).</summary>
    public string ListenAddress { get; set; } = "0.0.0.0";

    /// <summary>Porta TCP em que os aparelhos discam.</summary>
    public int Port { get; set; } = 8000;

    /// <summary>
    /// IP DESTE servidor como os aparelhos o enxergam na rede deles — é o que vai gravado no
    /// aparelho ao ativar o modo. Obrigatório para ativar pela tela.
    /// </summary>
    public string AdvertisedServerIp { get; set; } = string.Empty;

    /// <summary>Intervalo de keep-alive gravado no aparelho (segundos).</summary>
    public int KeepaliveSeconds { get; set; } = 30;

    /// <summary>
    /// Conexão sem nenhum pacote por mais que isto é derrubada (o aparelho reconecta). 0 = 3× o
    /// keep-alive, com piso de 90 s.
    /// </summary>
    public int IdleTimeoutSeconds { get; set; }

    public TimeSpan EffectiveIdleTimeout =>
        TimeSpan.FromSeconds(IdleTimeoutSeconds > 0 ? IdleTimeoutSeconds : Math.Max(90, 3 * KeepaliveSeconds));
}

/// <summary>Sonda de presença dos controladores (painel de status).</summary>
public sealed class HealthCheckOptions
{
    public const string SectionName = "HealthCheck";

    /// <summary>Intervalo entre ciclos de verificação (segundos).</summary>
    public int IntervalSeconds { get; set; } = 60;

    /// <summary>Timeout de cada sonda individual (segundos).</summary>
    public int ProbeTimeoutSeconds { get; set; } = 3;

    /// <summary>Verificações simultâneas por ciclo.</summary>
    public int MaxParallelChecks { get; set; } = 16;

    /// <summary>
    /// Permite, como ÚLTIMO recurso (ICMP bloqueado e sem ApiBaseUrl), o TCP connect na porta do
    /// SDK/monitoramento. Cada sonda dessas abre e derruba uma conexão na porta de protocolo do
    /// aparelho — prefira liberar ICMP ou configurar ApiBaseUrl e desligar isto.
    /// </summary>
    public bool AllowSdkPortFallback { get; set; } = true;

    /// <summary>
    /// Auto-relocalização por SN: quando um ciclo encontra aparelho(s) inalcançável(is), roda UMA
    /// varredura UDP broadcast e, se o SN cadastrado responder com IP DIFERENTE, atualiza o
    /// cadastro sozinho (o MAC aleatório dos 8190H troca o IP no reboot quando em DHCP). O
    /// broadcast não cruza VLAN — em servidor fora da L2 dos aparelhos a varredura só não acha nada.
    /// </summary>
    public bool AutoRelocateBySn { get; set; } = true;

    /// <summary>
    /// Intervalo mínimo entre varreduras de auto-relocalização (minutos). As portas UDP varridas
    /// são as padrão do sistema (8101 de fábrica + 60000 legado — ver DeviceDiscovery).
    /// </summary>
    public int RelocateScanMinutes { get; set; } = 10;
}
