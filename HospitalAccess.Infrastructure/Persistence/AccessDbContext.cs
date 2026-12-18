using HospitalAccess.Domain.Entities;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace HospitalAccess.Infrastructure.Persistence;

/// <summary>
/// EF Core DbContext (PostgreSQL). AccessLog é append-only por convenção:
/// nunca faça Update/Delete nele. Considere revogar permissões de escrita no banco.
/// </summary>
public class AccessDbContext : DbContext
{
    /// <summary>Nome da sequence do PostgreSQL usada para gerar UserCode de forma atômica e monotônica.</summary>
    public const string UserCodeSequence = "user_code_seq";

    private readonly IDataProtector _secretProtector;

    /// <summary>
    /// O provedor de proteção de dados é injetado pelo container (AddDbContext + AddDataProtection)
    /// e usado para criptografar em repouso a senha de comunicação dos controladores (ver
    /// OnModelCreating). Construtor único: evita ambiguidade de seleção do EF Core.
    /// </summary>
    public AccessDbContext(DbContextOptions<AccessDbContext> options, IDataProtectionProvider dataProtection) : base(options)
    {
        _secretProtector = dataProtection.CreateProtector("HospitalAccess.Controller.CommunicationPassword.v1");
    }

    public DbSet<User> Users => Set<User>();
    public DbSet<UserGroup> UserGroups => Set<UserGroup>();
    public DbSet<Controller> Controllers => Set<Controller>();
    public DbSet<AccessPermission> Permissions => Set<AccessPermission>();
    public DbSet<GroupControllerDefault> GroupControllerDefaults => Set<GroupControllerDefault>();
    public DbSet<UserAuditLog> UserAuditLogs => Set<UserAuditLog>();
    public DbSet<ControllerAuditLog> ControllerAuditLogs => Set<ControllerAuditLog>();
    public DbSet<DeviceSyncStatus> SyncStatuses => Set<DeviceSyncStatus>();
    public DbSet<AccessLog> AccessLogs => Set<AccessLog>();
    public DbSet<StaffUser> StaffUsers => Set<StaffUser>();
    public DbSet<AlarmEvent> AlarmEvents => Set<AlarmEvent>();
    public DbSet<EventPhoto> EventPhotos => Set<EventPhoto>();
    public DbSet<Holiday> Holidays => Set<Holiday>();
    public DbSet<ControllerTimeGroup> ControllerTimeGroups => Set<ControllerTimeGroup>();
    public DbSet<ControllerTimeGroupSegment> ControllerTimeGroupSegments => Set<ControllerTimeGroupSegment>();
    public DbSet<SystemSettings> SystemSettings => Set<SystemSettings>();
    public DbSet<BedStay> BedStays => Set<BedStay>();
    public DbSet<DeviceCommandTrace> DeviceCommandTraces => Set<DeviceCommandTrace>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Sequence dedicada para UserCode: geração atômica entre requisições concorrentes e
        // monotônica (nunca reusa o código de um usuário excluído, o que corromperia o histórico
        // de auditoria/acesso que guarda UserCode como snapshot sem FK).
        b.HasSequence<long>(UserCodeSequence).StartsAt(1).IncrementsBy(1);

        b.Entity<User>().HasIndex(u => u.UserCode).IsUnique();
        b.Entity<User>()
            .HasOne(u => u.Group)
            .WithMany(g => g.Users)
            .HasForeignKey(u => u.GroupId)
            .OnDelete(DeleteBehavior.SetNull);
        UseXminAsConcurrencyToken(b.Entity<User>());

        b.Entity<Controller>().HasIndex(c => c.SerialNumber).IsUnique();
        UseXminAsConcurrencyToken(b.Entity<Controller>());
        b.Entity<Controller>().Property(c => c.ConnectionMode).HasConversion<int>();
        b.Entity<Controller>().Property(c => c.EventChannel).HasConversion<int>();
        b.Entity<Controller>().Property(c => c.MaintenanceNote).HasMaxLength(200);

        // Porta do ADB do stick de TV. O padrão fica no BANCO, e não só na entidade, para que as
        // linhas já existentes recebam 5555 em vez de 0 ao aplicar a migration — 0 é porta
        // inválida e faria o painel recusar um leito cujo IP de TV fosse preenchido depois.
        b.Entity<Controller>().Property(c => c.TvPort).HasDefaultValue(5555);

        // Senha de comunicação criptografada em repouso (não trafega/armazena em claro). O valor
        // na entidade em memória continua em claro (o gateway usa direto); a conversão só afeta a
        // coluna (o tipo continua text — sem diferença de schema).
        var protector = _secretProtector;
        var encrypted = new ValueConverter<string, string>(
            plain => string.IsNullOrEmpty(plain) ? plain : protector.Protect(plain),
            stored => string.IsNullOrEmpty(stored) ? stored : Unprotect(protector, stored));
        b.Entity<Controller>().Property(c => c.CommunicationPassword).HasConversion(encrypted);
        // Senha do painel web (API HTTP) também criptografada em repouso.
        b.Entity<Controller>().Property(c => c.ApiPassword).HasConversion(encrypted);

        // Segredos administráveis pela tela de Configurações — mesmo protetor (valores vazios
        // passam sem cifrar, então o seed HasData abaixo não gera ciphertext em design-time).
        b.Entity<SystemSettings>().Property(s => s.DeviceDefaultCommunicationPassword).HasConversion(encrypted);
        b.Entity<SystemSettings>().Property(s => s.DeviceDefaultApiPassword).HasConversion(encrypted);
        b.Entity<SystemSettings>().Property(s => s.HomeAssistantToken).HasConversion(encrypted);

        b.Entity<GroupControllerDefault>().HasIndex(d => new { d.GroupId, d.ControllerId }).IsUnique();
        b.Entity<GroupControllerDefault>()
            .HasOne(d => d.Group)
            .WithMany(g => g.DefaultControllers)
            .HasForeignKey(d => d.GroupId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<GroupControllerDefault>()
            .HasOne(d => d.Controller)
            .WithMany()
            .HasForeignKey(d => d.ControllerId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<DeviceSyncStatus>()
            .HasIndex(s => new { s.UserId, s.ControllerId }).IsUnique();

        b.Entity<AccessLog>().HasIndex(l => l.TimestampUtc);
        b.Entity<AccessLog>().Property(l => l.Source).HasConversion<int>();
        // Deduplicação entre o push em tempo real e a coleta offline: um mesmo registro do
        // controlador (SN + nº de série) só entra uma vez. Índice parcial (só quando há nº de série).
        b.Entity<AccessLog>()
            .HasIndex(l => new { l.ControllerSerialNumber, l.RecordSerialNumber })
            .IsUnique()
            .HasFilter("\"RecordSerialNumber\" IS NOT NULL AND \"ControllerSerialNumber\" IS NOT NULL");

        // Configurações do sistema: linha única (singleton) com as políticas de retenção.
        b.Entity<SystemSettings>().HasData(new SystemSettings
        {
            Id = Domain.Entities.SystemSettings.SingletonId,
            EventPhotoRetentionDays = 90,
            UpdatedAtUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
        });

        // Gestão de leitos: no máximo 1 internação ATIVA (EndedAtUtc null) por leito; as
        // encerradas formam o histórico de mudanças. O User visitante de acesso pode ser
        // excluído sem perder o histórico (SetNull — PatientName é o snapshot).
        // Rastreamento de desempenho: índice pelo instante porque TODA leitura é por período
        // (exportar a janela, expurgar o que passou do prazo). Sem chave estrangeira para
        // Controllers de propósito — apagar um controlador não pode apagar o histórico da
        // medição que explica por que ele era lento.
        b.Entity<DeviceCommandTrace>().HasIndex(t => t.StartedAtUtc);
        b.Entity<DeviceCommandTrace>().HasIndex(t => new { t.ControllerId, t.StartedAtUtc });

        b.Entity<BedStay>()
            .HasIndex(s => s.ControllerId)
            .IsUnique()
            .HasFilter("\"EndedAtUtc\" IS NULL");
        b.Entity<BedStay>().HasIndex(s => s.StartedAtUtc);
        b.Entity<BedStay>()
            .HasOne(s => s.Controller)
            .WithMany()
            .HasForeignKey(s => s.ControllerId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<BedStay>()
            .HasOne(s => s.VisitorUser)
            .WithMany()
            .HasForeignKey(s => s.VisitorUserId)
            .OnDelete(DeleteBehavior.SetNull);
        b.Entity<BedStay>().Property(s => s.PatientName).HasMaxLength(200);

        b.Entity<UserAuditLog>().HasIndex(a => a.UserId);
        b.Entity<UserAuditLog>().HasIndex(a => a.TimestampUtc);

        b.Entity<ControllerAuditLog>().HasIndex(a => a.ControllerId);
        b.Entity<ControllerAuditLog>().HasIndex(a => a.TimestampUtc);

        b.Entity<StaffUser>().HasIndex(s => s.Username).IsUnique();

        b.Entity<AlarmEvent>().HasIndex(a => a.TimestampUtc);

        b.Entity<Holiday>().HasIndex(h => h.Index).IsUnique();

        // Grades de horário POR CONTROLADORA (antes eram globais). O número só é único dentro
        // de um aparelho — a grade 7 da Ala Norte não tem relação com a grade 7 da Recepção.
        b.Entity<ControllerTimeGroup>()
            .HasIndex(t => new { t.ControllerId, t.GroupNumber }).IsUnique();
        // Busca por conteúdo: é ela que faz o reaproveitamento custar um índice, não uma varredura.
        b.Entity<ControllerTimeGroup>()
            .HasIndex(t => new { t.ControllerId, t.ContentHash });
        b.Entity<ControllerTimeGroup>()
            .HasOne(t => t.Controller)
            .WithMany()
            .HasForeignKey(t => t.ControllerId)
            .OnDelete(DeleteBehavior.Cascade);

        b.Entity<ControllerTimeGroupSegment>()
            .HasOne(s => s.Group)
            .WithMany(t => t.Segments)
            .HasForeignKey(s => s.ControllerTimeGroupId)
            .OnDelete(DeleteBehavior.Cascade);
        b.Entity<ControllerTimeGroupSegment>()
            .HasIndex(s => new { s.ControllerTimeGroupId, s.Weekday, s.SegmentIndex }).IsUnique();

        // Todas as colunas de data são timestamptz (UTC). O Npgsql rejeita DateTime com Kind
        // Unspecified/Local; este conversor global normaliza a escrita para UTC e marca a leitura
        // como UTC, evitando 500 em inputs sem offset (ex.: <input datetime-local> no Brasil).
        ApplyUtcDateTimeConverter(b);

        base.OnModelCreating(b);
    }

    /// <summary>
    /// Concorrência otimista pela coluna de SISTEMA <c>xmin</c> do PostgreSQL: edições simultâneas
    /// do mesmo usuário/controlador falham com <c>DbUpdateConcurrencyException</c> em vez de
    /// last-write-wins silencioso. Não cria coluna nova — <c>xmin</c> já existe em toda tabela.
    ///
    /// <para>
    /// Isto era <c>UseXminAsConcurrencyToken()</c>, um atalho do provider Npgsql que ficou obsoleto
    /// na linha 8 e foi REMOVIDO na 10. O corpo abaixo é exatamente o que aquele atalho fazia, agora
    /// explícito: propriedade sombra <c>uint</c> mapeada no tipo <c>xid</c>, gerada pelo banco a cada
    /// INSERT/UPDATE e marcada como token de concorrência. Mantido num helper para que as duas
    /// entidades usem a mesma definição e o motivo fique junto do código.
    /// </para>
    /// </summary>
    private static void UseXminAsConcurrencyToken<TEntity>(EntityTypeBuilder<TEntity> entity)
        where TEntity : class
    {
        entity.Property<uint>("xmin")
            .HasColumnType("xid")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();
    }

    private static string Unprotect(IDataProtector protector, string stored)
    {
        try { return protector.Unprotect(stored); }
        catch { return stored; } // valor legado gravado em claro antes da criptografia
    }

    private static void ApplyUtcDateTimeConverter(ModelBuilder b)
    {
        var utc = new ValueConverter<DateTime, DateTime>(
            v => v.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : v.ToUniversalTime(),
            v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        var utcNullable = new ValueConverter<DateTime?, DateTime?>(
            v => v.HasValue ? (v.Value.Kind == DateTimeKind.Unspecified ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v.Value.ToUniversalTime()) : v,
            v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : v);

        foreach (var entity in b.Model.GetEntityTypes())
        {
            foreach (var prop in entity.GetProperties())
            {
                if (prop.ClrType == typeof(DateTime)) prop.SetValueConverter(utc);
                else if (prop.ClrType == typeof(DateTime?)) prop.SetValueConverter(utcNullable);
            }
        }
    }
}
