using HospitalAccess.Domain.Enums;

namespace HospitalAccess.Domain.Entities;

/// <summary>
/// Um dos 30 controladores faciais 8190H (tipo A33_Face). Cada controlador
/// representa fisicamente uma única porta — o hardware não suporta mais de um
/// relé de porta por controlador (comando "Remote Unlock" do protocolo não recebe
/// índice de relé). Por isso não existe uma entidade "Door" separada.
/// </summary>
public class Controller
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Nome da porta/controlador (ex.: "Portaria Principal", "Ala Norte - Enfermaria").</summary>
    public string Name { get; set; } = string.Empty;

    public string IpAddress { get; set; } = string.Empty;
    public int Port { get; set; }

    /// <summary>SN de 16 dígitos exigido pelo SDK.</summary>
    public string SerialNumber { get; set; } = string.Empty;

    /// <summary>Senha de comunicação. NUNCA versionar; carregar de config protegida.</summary>
    public string CommunicationPassword { get; set; } = string.Empty;

    // ---------------------------------------------------------------------------------------
    // API HTTP local do controlador (painel web do FC-8190H). Usada para LER o QRCode que o
    // aparelho gera por pessoa (o SDK binário não expõe esse campo) e, opcionalmente, provisionar
    // usuários via /api/People/New. Ver HospitalAccess.Infrastructure/Devices/DeviceHttpClient.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// URL base do painel web do controlador (ex.: "http://192.168.19.20"), SEM barra final.
    /// Vazio = este controlador não fala HTTP (só SDK) e é ignorado no fluxo de QR por API.
    /// </summary>
    public string ApiBaseUrl { get; set; } = string.Empty;

    /// <summary>Usuário do painel web (apenas referência/auditoria — o login do FC-8190H não tem campo de usuário).</summary>
    public string? ApiUsername { get; set; }

    /// <summary>
    /// Senha do admin do painel web. Criptografada em repouso (DataProtection), como a senha de
    /// comunicação. Em branco = usar o padrão global (Device:DefaultApiPassword). Ver ControllersController.
    /// </summary>
    public string ApiPassword { get; set; } = string.Empty;

    /// <summary>Token bearer da sessão HTTP, cacheado. O firmware invalida tokens antigos a cada login; re-logamos em 401.</summary>
    public string? ApiToken { get; set; }

    /// <summary>Quando o <see cref="ApiToken"/> foi obtido/renovado.</summary>
    public DateTime? ApiTokenUpdatedAtUtc { get; set; }

    /// <summary>Firmware &gt;= 4.28 habilita WaitRepeatMessage no upload de face.</summary>
    public bool SupportsWaitRepeatMessage { get; set; }

    /// <summary>Timeout por comando (ms). Configurável por controlador (latência de rede varia entre os 30).</summary>
    public int TimeoutMs { get; set; } = 3000;

    /// <summary>Tentativas de retry por comando antes de marcar falha.</summary>
    public int RestartCount { get; set; } = 3;

    /// <summary>
    /// Slug do quarto no Home Assistant (ex.: "quarto_101") — usado pelo módulo de gestão de
    /// leitos para disparar as automações (boas-vindas na TV etc.). Vazio = sem integração HA
    /// para este quarto.
    /// </summary>
    public string HomeAssistantRoomId { get; set; } = string.Empty;

    /// <summary>
    /// Este controlador representa um QUARTO/LEITO? Nem toda porta é um leito (vestiários,
    /// farmácia…) — só as marcadas aparecem na Gestão de Leitos.
    /// </summary>
    public bool IsRoom { get; set; }

    // ---------------------------------------------------------------------------------------
    // TV do quarto (stick Android). Aparelho SEPARADO da controladora de porta, no mesmo quarto:
    // o IpAddress acima é a controladora; este é o stick. Existe para a manutenção remota —
    // quando a conta de um serviço de streaming cai, o operador vê a tela e loga de novo sem
    // subir ao quarto. Ver docs/painel-tv-leitos.md.
    // ---------------------------------------------------------------------------------------

    /// <summary>
    /// IP do stick de TV deste quarto (ex.: "192.168.19.11"). Vazio = leito sem TV; o botão
    /// não aparece e os endpoints /api/tv devolvem 404.
    /// </summary>
    public string TvIpAddress { get; set; } = string.Empty;

    /// <summary>
    /// Porta do ADB no stick. 5555 em todo firmware testado — o campo existe para a exceção,
    /// não para o caso normal.
    /// </summary>
    public int TvPort { get; set; } = 5555;

    /// <summary>
    /// Última vez que o stick respondeu a um comando. Null = nunca visto. Atualizado pelo
    /// endpoint de status; serve de diagnóstico, não de monitoramento contínuo.
    /// </summary>
    public DateTime? TvLastSeenUtc { get; set; }

    /// <summary>
    /// Como o servidor se comunica com este controlador. Default <see cref="ControllerConnectionMode.TcpClient"/>
    /// (servidor disca para o controlador). Se o hardware exigir modo "phone home", troque para
    /// <see cref="ControllerConnectionMode.TcpServerClient"/>. Ver README seção 2.
    /// </summary>
    public ControllerConnectionMode ConnectionMode { get; set; } = ControllerConnectionMode.TcpClient;

    /// <summary>
    /// Qual canal CAPTURA os eventos de acesso deste controlador — <see cref="EventChannel.Sdk"/>
    /// (padrão, push/coleta pelo SDK TCP) ou <see cref="EventChannel.HttpPhoneHome"/> (piloto
    /// 2026-11: o aparelho empurra por HTTP em vez de TCP). O comando (abrir porta, cadastro)
    /// continua sempre pelo SDK/TCP nos dois casos — isto só decide a origem do log de acesso.
    /// Trocar aqui NÃO reconfigura o aparelho: ele precisa estar configurado localmente para
    /// discar no modo escolhido (não há comando remoto no SDK para isso).
    /// </summary>
    public EventChannel EventChannel { get; set; } = EventChannel.Sdk;

    /// <summary>Última vez que o relógio deste controlador foi sincronizado com o servidor.</summary>
    public DateTime? LastClockSyncAtUtc { get; set; }

    /// <summary>Última vez que o controlador respondeu a um health-check (heartbeat). Null = nunca visto.</summary>
    public DateTime? LastSeenUtc { get; set; }

    /// <summary>Mensagem do último erro de comunicação no health-check (quando offline).</summary>
    public string? LastReachError { get; set; }

    /// <summary>
    /// Em manutenção desde (UTC). Null = em operação. Porta em manutenção não recebe tráfego
    /// AUTOMÁTICO — monitoramento, coleta de registros, cadastros e remoções ficam em espera, sem
    /// tocar o aparelho — e volta ao normal ao sair da manutenção, sem perder permissões. Comandos
    /// manuais da tela continuam liberados ("Testar conexão" é como se confere que ela voltou).
    ///
    /// Existe por causa do Quarto 9: morto por semanas, ele sozinho consumia 20% de todo o tempo
    /// de comunicação (nov/2026) só para o sistema redescobrir, a cada ciclo, que não respondia.
    /// </summary>
    public DateTime? MaintenanceSinceUtc { get; set; }

    /// <summary>Motivo da manutenção, livre (ex.: "aguardando troca da fonte"). Até 200 caracteres.</summary>
    public string? MaintenanceNote { get; set; }

    public ICollection<AccessPermission> Permissions { get; set; } = new List<AccessPermission>();
}
