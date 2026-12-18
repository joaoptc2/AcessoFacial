using System.Net;
using System.Net.Sockets;
using HospitalAccess.Api.Options;
using HospitalAccess.Api.Services;
using HospitalAccess.Domain.Enums;
using HospitalAccess.Gateway;
using HospitalAccess.Gateway.Connections;
using HospitalAccess.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HospitalAccess.Api.Controllers;

/// <summary>
/// Modo "aparelho chama o servidor" por porta. A ativação é feita pelo canal que já funciona e
/// só troca o modo no cadastro DEPOIS que a conexão do aparelho chega ao servidor — se não
/// chegar, a porta continua como estava (o servidor segue discando para ela).
/// </summary>
public sealed class ControllerPhoneHomeController : ControllerEndpointBase
{
    private static readonly TimeSpan ConnectWait = TimeSpan.FromSeconds(30);

    private readonly PhoneHomeOptions _options;
    private readonly ILogger<ControllerPhoneHomeController> _logger;

    public ControllerPhoneHomeController(AccessDbContext db, IDeviceGateway gateway,
        IOptions<PhoneHomeOptions> options, ILogger<ControllerPhoneHomeController> logger)
        : base(db, gateway)
    {
        _options = options.Value;
        _logger = logger;
    }

    /// <summary>Estado do modo na porta. Com <c>device=true</c> também pergunta ao aparelho (um comando).</summary>
    [HttpGet("{id:guid}/phone-home")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> Get(Guid id, [FromQuery] bool device = false, CancellationToken ct = default)
    {
        var controller = await Db.Controllers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (controller is null) return NotFound();

        PhoneHomeClientStatus? deviceStatus = null;
        string? deviceError = null;
        if (device)
        {
            try
            {
                deviceStatus = await Gateway.ReadPhoneHomeClientStatusAsync(controller, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                deviceError = ex.Message;
            }
        }

        var session = Gateway.GetPhoneHomeSession(controller.SerialNumber);
        return Ok(new
        {
            ServerEnabled = _options.Enabled,
            ServerRunning = Gateway.IsPhoneHomeServerRunning,
            _options.AdvertisedServerIp,
            _options.Port,
            Active = controller.ConnectionMode == ControllerConnectionMode.TcpServerClient,
            Session = session is null ? null : new { session.RemoteIp, session.ConnectedAtUtc, session.LastSeenUtc },
            Device = deviceStatus,
            DeviceError = deviceError,
        });
    }

    [HttpPost("{id:guid}/phone-home/enable")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> Enable(Guid id, CancellationToken ct)
    {
        var controller = await Db.Controllers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (controller is null) return NotFound();

        if (!_options.Enabled || !Gateway.IsPhoneHomeServerRunning)
            return Conflict(new { error = "O servidor phone-home não está ligado. Configure PhoneHome:Enabled=true (e a porta) no servidor e reinicie o serviço." });
        if (!IPAddress.TryParse(_options.AdvertisedServerIp, out var advertised) || advertised.AddressFamily != AddressFamily.InterNetwork)
            return Conflict(new { error = "Configure PhoneHome:AdvertisedServerIp com o IPv4 deste servidor na rede dos aparelhos — é o endereço gravado no aparelho." });
        if (controller.ConnectionMode == ControllerConnectionMode.TcpServerClient && Gateway.GetPhoneHomeSession(controller.SerialNumber) is not null)
            return Ok(new { connected = true, alreadyActive = true });

        int connectStatus;
        try
        {
            connectStatus = await Gateway.ConfigurePhoneHomeClientAsync(
                controller, _options.AdvertisedServerIp, _options.Port, _options.KeepaliveSeconds, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            await AuditAsync(controller, "AtivarPhoneHome", success: false, error: ex.Message, ct);
            return StatusCode(502, new { error = $"Não foi possível configurar o aparelho: {ex.Message}" });
        }

        var session = await WaitForSessionAsync(controller.SerialNumber, ct);
        if (session is null)
        {
            var reason = DescribeConnectStatus(connectStatus);
            await AuditAsync(controller, "AtivarPhoneHome", success: false, error: $"sem conexão em {ConnectWait.TotalSeconds:0}s ({reason})", ct);
            return StatusCode(502, new
            {
                error = $"O aparelho foi configurado, mas não conectou ao servidor em {ConnectWait.TotalSeconds:0} s ({reason}). " +
                        $"A porta continua no modo atual. Confira se {_options.AdvertisedServerIp}:{_options.Port} é alcançável a partir da rede dos aparelhos (firewall) e tente de novo.",
                connectStatus,
            });
        }

        // A conexão é a fonte da verdade a partir de agora: modo e IP saem dela.
        var newApiBaseUrl = RelocateRules.FollowDerivedApiBaseUrl(controller.ApiBaseUrl, controller.IpAddress, session.RemoteIp);
        await Db.Controllers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.ConnectionMode, ControllerConnectionMode.TcpServerClient)
                .SetProperty(c => c.IpAddress, session.RemoteIp)
                .SetProperty(c => c.ApiBaseUrl, newApiBaseUrl)
                .SetProperty(c => c.LastSeenUtc, DateTime.UtcNow)
                .SetProperty(c => c.LastReachError, (string?)null), ct);

        // Larga o estado do modo antigo (conexão em que o servidor discava, disjuntor, gate): os
        // próximos comandos já saem pela conexão do aparelho.
        Gateway.ForgetController(controller);
        await AuditAsync(controller, $"AtivarPhoneHome ({session.RemoteIp})", success: true, error: null, ct);
        _logger.LogWarning("Phone-home ativado em {Name} (SN {Sn}), conectado a partir de {Ip}.",
            controller.Name, controller.SerialNumber, session.RemoteIp);

        return Ok(new { connected = true, session.RemoteIp, connectStatus });
    }

    /// <summary>
    /// Volta a porta para o modo em que o servidor disca. Com <c>force=true</c> troca só o
    /// cadastro, mesmo sem conseguir desligar o modo cliente no aparelho (aparelho fora do ar).
    /// </summary>
    [HttpPost("{id:guid}/phone-home/disable")]
    [Authorize(Roles = "Admin,Operator")]
    public async Task<IActionResult> Disable(Guid id, [FromQuery] bool force = false, CancellationToken ct = default)
    {
        var controller = await Db.Controllers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, ct);
        if (controller is null) return NotFound();

        try
        {
            await Gateway.DisablePhoneHomeClientAsync(controller, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (!force)
            {
                await AuditAsync(controller, "DesativarPhoneHome", success: false, error: ex.Message, ct);
                return StatusCode(502, new { error = $"Não foi possível desligar o modo cliente no aparelho: {ex.Message}. Use 'forçar' para trocar só o cadastro." });
            }
        }

        await Db.Controllers.Where(c => c.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(c => c.ConnectionMode, ControllerConnectionMode.TcpClient), ct);
        Gateway.ForgetController(controller);
        await AuditAsync(controller, force ? "DesativarPhoneHome (forçado)" : "DesativarPhoneHome", success: true, error: null, ct);
        return NoContent();
    }

    private async Task<PhoneHomeSession?> WaitForSessionAsync(string serialNumber, CancellationToken ct)
    {
        var deadline = DateTime.UtcNow + ConnectWait;
        while (DateTime.UtcNow < deadline)
        {
            if (Gateway.GetPhoneHomeSession(serialNumber) is { } session) return session;
            await Task.Delay(500, ct);
        }
        return Gateway.GetPhoneHomeSession(serialNumber);
    }

    private static string DescribeConnectStatus(int status) => status switch
    {
        1 => "o aparelho disse que conectou",
        2 => "servidor não configurado no aparelho",
        3 => "parâmetro de servidor inválido",
        4 => "falha ao conectar por TCP",
        5 => "servidor sem resposta",
        6 => "parâmetros de rede do aparelho inválidos",
        7 => "cabo de rede desconectado",
        8 => "Wi-Fi desconectado",
        _ => "o aparelho não respondeu ao pedido de conexão",
    };
}
