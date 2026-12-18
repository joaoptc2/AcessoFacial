using System.Collections.Concurrent;
using System.Threading.Channels;
using HospitalAccess.Api.Options;
using HospitalAccess.Domain.Entities;
using HospitalAccess.Gateway;
using HospitalAccess.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace HospitalAccess.Api.Services;

/// <summary>
/// Abre o servidor phone-home (PhoneHome:Enabled) e mantém o cadastro em dia com as conexões
/// que os aparelhos abrem: IP de origem novo vira o IP do cadastro (com DHCP + MAC aleatório o
/// IP muda a cada reinício) e a conexão conta como "visto agora". O evento do gateway só
/// enfileira; um único consumidor grava, fora da thread de IO do SDK.
/// </summary>
public sealed class PhoneHomeBackgroundService : BackgroundService
{
    private static readonly TimeSpan UnknownWarningInterval = TimeSpan.FromHours(1);

    private readonly IDeviceGateway _gateway;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly PhoneHomeOptions _options;
    private readonly ILogger<PhoneHomeBackgroundService> _logger;
    private readonly Channel<PhoneHomeContact> _contacts = Channel.CreateBounded<PhoneHomeContact>(
        new BoundedChannelOptions(1024) { SingleReader = true, FullMode = BoundedChannelFullMode.DropOldest });
    private readonly ConcurrentDictionary<string, DateTime> _unknownWarnedAt = new();

    public PhoneHomeBackgroundService(IDeviceGateway gateway, IServiceScopeFactory scopeFactory,
        IOptions<PhoneHomeOptions> options, ILogger<PhoneHomeBackgroundService> logger)
    {
        _gateway = gateway;
        _scopeFactory = scopeFactory;
        _options = options.Value;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!_options.Enabled)
        {
            _logger.LogInformation("Phone-home desligado (PhoneHome:Enabled=false): o servidor só disca para os aparelhos.");
            return;
        }

        _gateway.PhoneHomeContactReceived += OnContact;
        try
        {
            var started = await _gateway.StartPhoneHomeServerAsync(
                _options.ListenAddress, _options.Port, _options.EffectiveIdleTimeout, stoppingToken);
            if (started)
                _logger.LogInformation("Phone-home: servidor TCP escutando em {Addr}:{Port}.", _options.ListenAddress, _options.Port);
            else
                _logger.LogError(
                    "Phone-home: não foi possível abrir {Addr}:{Port} (porta em uso ou sem permissão). Aparelhos no modo phone-home ficam sem comunicação.",
                    _options.ListenAddress, _options.Port);

            await foreach (var contact in _contacts.Reader.ReadAllAsync(stoppingToken))
            {
                try
                {
                    await HandleAsync(contact, stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Phone-home: falha ao registrar a conexão do aparelho SN {Sn}.", contact.SerialNumber);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // desligamento normal
        }
        finally
        {
            _gateway.PhoneHomeContactReceived -= OnContact;
        }
    }

    private void OnContact(object? sender, PhoneHomeContact contact) => _contacts.Writer.TryWrite(contact);

    private async Task HandleAsync(PhoneHomeContact contact, CancellationToken ct)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
        var controller = await db.Controllers.AsNoTracking().FirstOrDefaultAsync(c => c.SerialNumber == contact.SerialNumber, ct);
        var now = DateTime.UtcNow;

        switch (PhoneHomeRules.Decide(controller, contact.RemoteIp))
        {
            case PhoneHomeRules.Outcome.UnknownDevice:
                if (!_unknownWarnedAt.TryGetValue(contact.SerialNumber, out var warned) || now - warned > UnknownWarningInterval)
                {
                    _unknownWarnedAt[contact.SerialNumber] = now;
                    _logger.LogWarning(
                        "Phone-home: o aparelho SN {Sn} conectou a partir de {Ip}, mas esse SN não está cadastrado. Cadastre-o ou desligue o modo cliente nele.",
                        contact.SerialNumber, contact.RemoteIp);
                }
                return;

            case PhoneHomeRules.Outcome.NotPhoneHomeMode:
                _logger.LogInformation(
                    "Phone-home: {Name} (SN {Sn}) conectou a partir de {Ip}, mas está cadastrado no modo em que o servidor disca — o IP do cadastro não é alterado.",
                    controller!.Name, contact.SerialNumber, contact.RemoteIp);
                return;

            case PhoneHomeRules.Outcome.SameIp:
                // ExecuteUpdate: o Controller tem token de concorrência (xmin); um save rastreado
                // colidiria com as edições da tela por causa de um mero "visto agora".
                await db.Controllers.Where(c => c.Id == controller!.Id)
                    .ExecuteUpdateAsync(s => s
                        .SetProperty(c => c.LastSeenUtc, now)
                        .SetProperty(c => c.LastReachError, (string?)null), ct);
                return;

            case PhoneHomeRules.Outcome.IpChanged:
                await ApplyNewIpAsync(db, controller!, contact.RemoteIp, now, ct);
                return;
        }
    }

    private async Task ApplyNewIpAsync(AccessDbContext db, Controller controller, string newIp, DateTime now, CancellationToken ct)
    {
        var oldIp = controller.IpAddress;
        var newApiBaseUrl = RelocateRules.FollowDerivedApiBaseUrl(controller.ApiBaseUrl, oldIp, newIp);
        await db.Controllers.Where(c => c.Id == controller.Id)
            .ExecuteUpdateAsync(s => s
                .SetProperty(c => c.IpAddress, newIp)
                .SetProperty(c => c.ApiBaseUrl, newApiBaseUrl)
                .SetProperty(c => c.LastSeenUtc, now)
                .SetProperty(c => c.LastReachError, (string?)null), ct);

        db.ControllerAuditLogs.Add(new ControllerAuditLog
        {
            ControllerId = controller.Id,
            ControllerName = controller.Name,
            Action = $"IpPhoneHome {oldIp}→{newIp}",
            PerformedByUsername = null,
            Success = true,
        });
        await db.SaveChangesAsync(ct);

        _logger.LogWarning("Phone-home: o IP de {Name} (SN {Sn}) mudou de {OldIp} para {NewIp} — cadastro atualizado.",
            controller.Name, controller.SerialNumber, oldIp, newIp);

        // Com DHCP, o IP que este aparelho acabou de pegar pode ser o que outro controlador ainda
        // tem no cadastro — numa porta em que o servidor disca, os comandos iriam para o aparelho errado.
        var clash = await db.Controllers.AsNoTracking()
            .Where(c => c.Id != controller.Id && c.IpAddress == newIp)
            .Select(c => c.Name)
            .ToListAsync(ct);
        if (clash.Count > 0)
            _logger.LogWarning(
                "Phone-home: o IP {Ip} agora é de {Name}, mas ainda está cadastrado em: {Others}. Corrija o cadastro deles (relocalizar) ou passe-os também para o modo phone-home.",
                newIp, controller.Name, string.Join(", ", clash));
    }
}
