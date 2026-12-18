using System.Text;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using HospitalAccess.Api.Auth;
using HospitalAccess.Api.Options;
using HospitalAccess.Api.Services;
using HospitalAccess.Application.Diagnostics;
using HospitalAccess.Application.Qr;
using HospitalAccess.Application.Sync;
using HospitalAccess.Gateway;
using HospitalAccess.Gateway.Connections;
using HospitalAccess.Infrastructure.Devices;
using HospitalAccess.Infrastructure.Persistence;
using HospitalAccess.Infrastructure.Qr;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

var builder = WebApplication.CreateBuilder(args);

// Modo de desenvolvimento: espelha os logs importantes num buffer em memória para a tela
// "Logs (Dev)". O provider é registrado sempre, mas só captura com o toggle ativo (persistido
// em SystemSettings, carregado após o build do app) — custo zero desligado.
var devLogBuffer = new HospitalAccess.Api.Services.DevLogBuffer();
builder.Services.AddSingleton(devLogBuffer);
builder.Logging.AddProvider(new HospitalAccess.Api.Services.DevLogLoggerProvider(devLogBuffer));

// Enums como string no JSON (ex.: AccessMethod, AlarmKind, SyncState) — os tipos TS do
// front-end React já assumem essa representação.
builder.Services.AddControllers(o => o.Filters.Add<DeviceTraceTriggerFilter>())
    .AddJsonOptions(o => o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Proteção de dados: criptografa em repouso as senhas dos controladores (CommunicationPassword,
// ApiPassword — ver AccessDbContext). O CHAVEIRO PRECISA SER PERSISTIDO num diretório FIXO: sem
// isso (o default guarda em local volátil/efêmero), um restart ou redeploy gera chaves novas e as
// senhas já cifradas ficam INDECIFRÁVEIS — o SDK então rejeita a senha com "Password Is Error".
// SetApplicationName fixo mantém o mesmo escopo de proteção entre reinícios/instâncias.
// O diretório precisa ser gravável pelo usuário do serviço e entrar no backup.
var dpKeysPath = builder.Configuration["DataProtection:KeysPath"];
if (string.IsNullOrWhiteSpace(dpKeysPath)) dpKeysPath = "/var/lib/hospitalaccess/dpkeys";
try
{
    Directory.CreateDirectory(dpKeysPath);
    // Sonda de escrita: se o diretório NÃO for gravável pelo usuário do serviço, a criptografia de
    // segredos (Protect) só falharia na hora de SALVAR uma senha — virando um 500 opaco. Detectar
    // aqui, no boot, transforma isso numa mensagem clara no log.
    var probe = Path.Combine(dpKeysPath, ".write-probe");
    File.WriteAllText(probe, "ok");
    File.Delete(probe);
}
catch (Exception ex)
{
    Console.Error.WriteLine(
        $"[DataProtection] ATENÇÃO: o diretório de chaves '{dpKeysPath}' não é gravável ({ex.GetType().Name}: {ex.Message}).\n" +
        "  Consequência: SALVAR a senha de um controlador falha com erro 500 (não dá para criptografar) e o chaveiro não persiste.\n" +
        "  Correção: aponte DataProtection__KeysPath para um diretório gravável e persistente, OU dê posse do diretório ao usuário do serviço.\n" +
        $"  Ex.: sudo install -d -o <usuario-do-servico> -g <grupo> {dpKeysPath}");
}
builder.Services.AddDataProtection()
    .SetApplicationName("HospitalAccess")
    .PersistKeysToFileSystem(new DirectoryInfo(dpKeysPath));

// Banco (PostgreSQL). Connection string via config/secrets, nunca no código.
// Fail-fast: sem a connection string o app subiria e só quebraria no primeiro acesso ao
// banco (seeder), com um stack cru "The ConnectionString property has not been initialized".
var postgresConnectionString = builder.Configuration.GetConnectionString("Postgres");
if (string.IsNullOrWhiteSpace(postgresConnectionString))
{
    throw new InvalidOperationException(
        "ConnectionStrings:Postgres não configurada. Defina via user-secrets (dev, carregam só em " +
        "ASPNETCORE_ENVIRONMENT=Development) ou via variável de ambiente ConnectionStrings__Postgres " +
        "(produção). Ver README e appsettings.example.json.");
}
builder.Services.AddDbContext<AccessDbContext>(o => o.UseNpgsql(postgresConnectionString));

// Módulo QR (lógica pura de protocolo).
builder.Services.AddSingleton<QrAccessTokenService>();
builder.Services.AddSingleton<IQrImageEncoder, QrCoderImageEncoder>();

// Fuso horário dos controladores: a validade (Expiry) é gravada no aparelho em horário LOCAL.
// Configurável em Device:TimeZone (IANA, ex.: "America/Sao_Paulo"); padrão Brasil (UTC-3).
var deviceTimeZoneId = builder.Configuration["Device:TimeZone"] ?? "America/Sao_Paulo";
TimeZoneInfo deviceTimeZone;
try
{
    deviceTimeZone = TimeZoneInfo.FindSystemTimeZoneById(deviceTimeZoneId);
}
catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
{
    // Fallback seguro: fuso fixo UTC-3, para não derrubar o app se o id não existir no host.
    deviceTimeZone = TimeZoneInfo.CreateCustomTimeZone("DeviceTZ", TimeSpan.FromHours(-3), "DeviceTZ", "DeviceTZ");
}
builder.Services.AddSingleton(deviceTimeZone);

// Opções operacionais dos serviços de dispositivo (intervalos, backoff, sondas). Defaults
// reproduzem o comportamento anterior; todas as chaves documentadas no appsettings.example.json.
builder.Services.Configure<SyncRetryOptions>(builder.Configuration.GetSection(SyncRetryOptions.SectionName));
builder.Services.Configure<SyncQueueOptions>(builder.Configuration.GetSection(SyncQueueOptions.SectionName));
builder.Services.Configure<MonitoringOptions>(builder.Configuration.GetSection(MonitoringOptions.SectionName));
builder.Services.Configure<OfflineCollectionOptions>(builder.Configuration.GetSection(OfflineCollectionOptions.SectionName));
builder.Services.Configure<HealthCheckOptions>(builder.Configuration.GetSection(HealthCheckOptions.SectionName));

// Diagnóstico de desempenho dos aparelhos: UMA instância que é, ao mesmo tempo, o destino das
// medições (IDeviceTraceSink) e o serviço que as grava em lote. Registrar as duas faces
// apontando para o mesmo singleton é o que garante que a fila em memória é uma só.
builder.Services.AddSingleton<DeviceTraceRecorder>();
builder.Services.AddSingleton<IDeviceTraceSink>(sp => sp.GetRequiredService<DeviceTraceRecorder>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<DeviceTraceRecorder>());

// Gateway de dispositivos (SDK DoNetDrive). Singleton: o ConnectorAllocator é único.
// PhoneHomeSessions: quem está conectado no servidor phone-home — a MESMA instância na fábrica
// (que manda os comandos pela conexão do aparelho) e no gateway (que a alimenta).
builder.Services.Configure<PhoneHomeOptions>(builder.Configuration.GetSection(PhoneHomeOptions.SectionName));
builder.Services.AddSingleton<HospitalAccess.Gateway.Connections.PhoneHomeSessions>();
builder.Services.AddSingleton<ControllerConnectionFactory>();
builder.Services.AddSingleton<IDeviceGateway>(sp => new DoNetDriveGateway(
    sp.GetRequiredService<ControllerConnectionFactory>(),
    sp.GetRequiredService<TimeZoneInfo>(),
    sp.GetRequiredService<ILogger<DoNetDriveGateway>>(),
    sp.GetRequiredService<HospitalAccess.Gateway.Connections.PhoneHomeSessions>())
{
    FaceUploadWireRetries = sp.GetRequiredService<IOptions<SyncRetryOptions>>().Value.FaceUploadWireRetries,
    TraceSink = sp.GetRequiredService<IDeviceTraceSink>(),
});

// Integração HTTP com o painel web dos controladores (para LER o QRCode que o aparelho gera e,
// opcionalmente, provisionar via /api/People/New). Senha padrão global em Device:DefaultApiPassword.
builder.Services.Configure<DeviceHttpOptions>(builder.Configuration.GetSection(DeviceHttpOptions.SectionName));
builder.Services.AddSingleton<DeviceHttpClientFactory>();

// Leitura/provisão do QR real via API HTTP do controlador (o QR que o aparelho valida).
builder.Services.AddScoped<DeviceQrService>();

// Propaga as portas padrão do grupo organizacional para os membros (base + extras manuais).
builder.Services.AddScoped<GroupAccessService>();

// Sincronização multi-controlador e expiração de visitantes.
builder.Services.AddScoped<IUserSyncService, UserSyncService>();
builder.Services.AddScoped<IVisitorExpirationJob, VisitorExpirationJob>();
builder.Services.AddHostedService<VisitorExpirationBackgroundService>();

// Fila de sincronização: processa os cadastros/edições UM DE CADA VEZ ("por partes"), evitando o
// CommandStatus_Timeout que ocorria com vários AddPersonAndImage concorrentes no mesmo controlador.
builder.Services.AddSingleton<UserSyncQueue>();
builder.Services.AddSingleton<IUserSyncQueue>(sp => sp.GetRequiredService<UserSyncQueue>());
builder.Services.AddHostedService<UserSyncQueueWorker>();

// Guarda de reentrância das operações pesadas por endpoint (resync-all, sync-all de
// feriados/grades): cliques repetidos não empilham execuções concorrentes no hardware.
builder.Services.AddSingleton<SingleFlight>();

// Snapshot das migrations pendentes (verificado no boot): quando o binário sobe na frente do
// banco, o startup loga erro destacado e o painel mostra a faixa "banco desatualizado".
builder.Services.AddSingleton<DatabaseSchemaState>();

// Estado da auditoria de pessoal de TODOS os controladores. A varredura passou a rodar em
// segundo plano (ver ControllersController.StartPersonnelAuditAll): a versão síncrona podia
// levar >20 min com aparelhos lentos e era cortada pelo proxy reverso muito antes disso.
builder.Services.AddSingleton<PersonnelAuditState>();

// Configurações efetivas em runtime: o que a tela de Configurações salvar no banco tem
// precedência; vazio herda o appsettings. Também é a fonte da senha padrão dos aparelhos
// (comunicação + painel web) via as interfaces de defaults do Gateway/Infrastructure.
builder.Services.AddSingleton<RuntimeSettingsProvider>();
builder.Services.AddSingleton<HospitalAccess.Gateway.IDeviceSecretDefaults>(sp => sp.GetRequiredService<RuntimeSettingsProvider>());
builder.Services.AddSingleton<HospitalAccess.Infrastructure.Devices.IDeviceHttpSecretDefaults>(sp => sp.GetRequiredService<RuntimeSettingsProvider>());

// Gestão de leitos + integração Home Assistant (REST + token, mesma rede; best-effort).
builder.Services.Configure<HomeAssistantOptions>(builder.Configuration.GetSection(HomeAssistantOptions.SectionName));
builder.Services.Configure<BedManagementOptions>(builder.Configuration.GetSection(BedManagementOptions.SectionName));
builder.Services.AddSingleton<HomeAssistantClient>();
builder.Services.AddSingleton<WelcomeImageService>();

// Painel de TV dos leitos: canal ADB com os sticks Android dos quartos, para manutenção remota
// (relogar um serviço de streaming que caiu sem entrar no quarto). Singleton porque guarda um
// semáforo por aparelho — dois comandos simultâneos no mesmo stick disputariam o transporte.
builder.Services.Configure<TvOptions>(builder.Configuration.GetSection(TvOptions.SectionName));
builder.Services.AddSingleton<AdbClient>();

// Grades de horário por controladora: aloca as 64 posições do aparelho, libera as órfãs e
// reescreve a tabela. Scoped porque usa o DbContext.
builder.Services.AddScoped<ControllerTimeGroupService>();
builder.Services.AddScoped<ControllerMaintenanceService>();

// Reprocessa sincronizações pendentes/falhas: reenfileira na fila serial (não processa em paralelo).
// O heartbeat guarda a última varredura — a tela de Sincronizações usa como prova de vida.
builder.Services.AddSingleton<SyncScanHeartbeat>();
builder.Services.AddHostedService<SyncRetryBackgroundService>();

// Ativa e mantém o monitoramento em tempo real (BeginWatch) em todos os controladores — sem isto
// o 8190H não empurra eventos (default OFF, não persiste após reboot; protocolo Classe I 0x01 0x0B,
// push na Classe IX). Re-arme condicionado por push recente/ReadWatchState (ver o serviço).
builder.Services.AddHostedService<DeviceMonitoringBackgroundService>();

// Coleta de retaguarda dos registros offline (recupera eventos ocorridos com o servidor fora do ar).
builder.Services.AddHostedService<OfflineRecordCollectorBackgroundService>();

// Heartbeat/health-check dos controladores (alimenta o painel de status).
builder.Services.AddHostedService<DeviceHealthBackgroundService>();

// Servidor phone-home (PhoneHome:Enabled): os aparelhos discam para cá e o IP do cadastro
// acompanha a conexão — com DHCP e MAC aleatório, o IP muda a cada reinício.
builder.Services.AddHostedService<PhoneHomeBackgroundService>();

// Expurgo de dados conforme a política de retenção (LGPD, ver tela de Configurações).
builder.Services.AddHostedService<DataRetentionBackgroundService>();

// Cópia de segurança (pg_dump + chaveiro da DataProtection, num zip só). Era a única lacuna com
// perda IRREVERSÍVEL: sem cópia, uma falha de disco leva junto o cadastro, as fotos e todo o
// histórico de acessos. Administrável pela tela (listar/gerar/baixar) em /api/backups.
builder.Services.Configure<BackupOptions>(builder.Configuration.GetSection(BackupOptions.SectionName));builder.Services.AddSingleton<BackupService>();
builder.Services.AddHostedService<BackupBackgroundService>();

// Escuta de eventos em tempo real -> AccessLog (append-only).
builder.Services.AddHostedService<AccessEventRecorder>();
builder.Services.AddHostedService<AlarmEventRecorder>();

// Autenticação/autorização por papéis (admin, operador, recepção).
// Jwt:Key DEVE vir de secrets/config protegida (user-secrets em dev, env var/Key Vault em produção).
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
builder.Services.AddSingleton<JwtTokenService>();

var jwtOptions = builder.Configuration.GetSection(JwtOptions.SectionName).Get<JwtOptions>() ?? new JwtOptions();

// Fail-fast: HS256 exige chave de pelo menos 256 bits (32 bytes). Uma chave ausente/curta só
// falharia no primeiro login (ou, pior, validaria tokens com chave fraca) — barrar já na subida.
if (Encoding.UTF8.GetByteCount(jwtOptions.Key) < 32)
{
    throw new InvalidOperationException(
        "Jwt:Key ausente ou curta demais. Configure uma chave de pelo menos 32 bytes " +
        "(user-secrets em dev, variável de ambiente/cofre em produção). Ver README.");
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(o =>
    {
        o.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidateAudience = true,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            ValidIssuer = jwtOptions.Issuer,
            ValidAudience = jwtOptions.Audience,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtOptions.Key)),
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });
builder.Services.AddAuthorization();

// Proxy reverso / túnel: de quem aceitamos os cabeçalhos que dizem o IP real do cliente.
// Sem isso, o RemoteIpAddress é sempre o do proxy e o rate limit por IP vira um balde só.
builder.Services.Configure<NetworkOptions>(builder.Configuration.GetSection(NetworkOptions.SectionName));

// Rate limiting: protege o login contra brute force de senha de staff. Janela fixa por IP,
// pequena o suficiente para travar tentativas automatizadas sem atrapalhar o uso normal.
// A política "device-callback" protege o phone-home dos aparelhos, que é [AllowAnonymous] por
// limitação do firmware (não sabe enviar cabeçalho de autenticação) — ver DeviceCallbackController.
var callbackPermitPerMinute = builder.Configuration.GetValue<int?>("Device:CallbackRateLimitPerMinute") ?? 120;
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.AddPolicy("login", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = 10,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));

    // Teto por IP de origem. Com IP fixo por controlador (o cenário on-premise deste sistema),
    // a partição é efetivamente por aparelho e 120/min é ordens de grandeza acima do tráfego
    // real de passagens. Se TODOS os controladores saírem por um mesmo IP (NAT), suba
    // Device:CallbackRateLimitPerMinute proporcionalmente ao número de aparelhos.
    options.AddPolicy("device-callback", httpContext =>
        RateLimitPartition.GetFixedWindowLimiter(
            partitionKey: httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown",
            factory: _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = callbackPermitPerMinute,
                Window = TimeSpan.FromMinutes(1),
                QueueLimit = 0,
            }));
});

var app = builder.Build();

using (var scope = app.Services.CreateScope())
{
    var db = scope.ServiceProvider.GetRequiredService<AccessDbContext>();
    var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("Startup");

    // ANTES de qualquer query: se o deploy esqueceu a migration (docs §13), este é o único
    // lugar que explica o porquê dos 42703 que virão. O serviço continua subindo — as telas
    // não afetadas seguem operando — mas o log e o painel (StatusBanner) acusam na hora.
    try
    {
        var pendingMigrations = (await db.Database.GetPendingMigrationsAsync()).ToList();
        if (pendingMigrations.Count > 0)
        {
            app.Services.GetRequiredService<DatabaseSchemaState>().SetPending(pendingMigrations);
            logger.LogError(
                "BANCO DESATUALIZADO: {Count} migration(s) pendente(s): {Migrations}. Aplique o script " +
                "idempotente (docs/instalacao-servidor-linux.md, seção 13) e reinicie o serviço — até lá, " +
                "consultas às tabelas/colunas dessas migrations VÃO falhar (ex.: 42703 column does not exist).",
                pendingMigrations.Count, string.Join(", ", pendingMigrations));
        }
    }
    catch (Exception ex)
    {
        // Banco inacessível no boot não pode derrubar nem mascarar a subida — o health-check
        // e as próprias queries vão acusar em seguida.
        logger.LogWarning(ex, "Não foi possível verificar migrations pendentes no boot.");
    }

    await StaffUserSeeder.SeedAsync(db, builder.Configuration, logger);

    // Restaura o toggle do modo de desenvolvimento (persistido em SystemSettings; leitura por
    // chave — FirstOrDefault sem filtro dispara o warning de EF "First without OrderBy").
    var devMode = await db.SystemSettings
        .Where(s => s.Id == HospitalAccess.Domain.Entities.SystemSettings.SingletonId)
        .Select(s => s.DevelopmentModeEnabled)
        .FirstOrDefaultAsync();
    devLogBuffer.SetEnabled(devMode);
    if (devMode) logger.LogInformation("Modo de desenvolvimento ATIVO (persistido) — logs espelhados em /api/devlogs.");
}

// PRIMEIRO middleware do pipeline, de propósito: atrás de Nginx e/ou do túnel da Cloudflare, o
// RemoteIpAddress da conexão é o do PROXY (127.0.0.1), não o do cliente. Rate limiter, trilha de
// auditoria, conferência de procedência do phone-home e o handler de erro precisam do IP real —
// então a correção tem de vir antes de todos eles. Ver ClientIpMiddleware/ClientIpResolver.
app.UseMiddleware<HospitalAccess.Api.Middleware.ClientIpMiddleware>();

if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.UseDeveloperExceptionPage();
}
else
{
    // Sem isto, uma exceção não tratada em produção resulta em resposta 500 com corpo
    // vazio (comportamento padrão do ASP.NET Core) — o front-end então exibe uma caixa
    // vermelha sem nenhuma mensagem, já que só sabe mostrar response.Content.
    app.UseExceptionHandler(errorApp => errorApp.Run(async context =>
    {
        var error = context.Features.Get<IExceptionHandlerFeature>()?.Error;
        // ID de correlação: vai para o log com a exceção completa e é devolvido ao cliente, para o
        // suporte cruzar sem que a mensagem/stack da exceção seja exposta na resposta.
        var correlationId = context.TraceIdentifier;
        app.Logger.LogError(error, "Erro não tratado ({CorrelationId}) em {Method} {Path}",
            correlationId, context.Request.Method, context.Request.Path);

        // Classificação em UnhandledErrorResponse (pura, coberta por testes): a tradução de
        // exceção em mensagem acionável é regra de negócio de operação, não detalhe do pipeline.
        var kind = UnhandledErrorResponse.Classify(error);
        var pendingMigrations = app.Services.GetRequiredService<DatabaseSchemaState>().PendingMigrations;

        context.Response.StatusCode = UnhandledErrorResponse.StatusCodeFor(kind);
        context.Response.ContentType = "text/plain; charset=utf-8";
        await context.Response.WriteAsync(
            UnhandledErrorResponse.MessageFor(kind, pendingMigrations, correlationId));
    }));
}

// Serve o front-end React (HospitalAccess.Web.React, build em wwwroot/) no mesmo
// processo/porta da API — "npm run build" nesse projeto já aponta o outDir para cá.
// MapFallbackToFile depois de MapControllers: só assume rotas que nenhum endpoint de API
// bateu, para que o React Router funcione em refresh de uma rota tipo /controllers.
app.UseDefaultFiles();
app.UseStaticFiles();

// Telas de boas-vindas dos leitos: diretório PÚBLICO (sem auth, por design — o Home Assistant
// busca o JPG daqui) servido em /welcome/*, FORA do wwwroot (que o build do React pode limpar).
// Contém apenas a arte com o nome do paciente; mantenha o servidor na rede interna.
var welcomeDir = app.Services.GetRequiredService<IOptions<BedManagementOptions>>().Value.WelcomeOutputDirectory;
try
{
    Directory.CreateDirectory(welcomeDir);
    app.UseStaticFiles(new StaticFileOptions
    {
        FileProvider = new Microsoft.Extensions.FileProviders.PhysicalFileProvider(welcomeDir),
        RequestPath = "/welcome",
    });
}
catch (Exception ex)
{
    app.Logger.LogWarning(ex,
        "Não foi possível preparar o diretório público das telas de boas-vindas ({Dir}) — o módulo de leitos funciona, mas sem servir os JPGs.",
        welcomeDir);
}

app.UseRateLimiter();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.MapFallbackToFile("index.html");
app.Run();
