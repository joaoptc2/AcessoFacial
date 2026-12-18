using DoNetDrive.Core.Connector.TCPServer.Client;
using HospitalAccess.Api.Services;
using HospitalAccess.Domain.Entities;
using HospitalAccess.Domain.Enums;
using HospitalAccess.Gateway;
using HospitalAccess.Gateway.Connections;
using Xunit;

namespace HospitalAccess.Tests.Devices;

public class PhoneHomeSessionsTests
{
    private const string Sn = "0000000000000001";
    private static readonly DateTime T0 = new(2026, 12, 18, 3, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Primeiro_pacote_cria_a_sessao_e_nao_tem_anterior()
    {
        var sessions = new PhoneHomeSessions();
        Assert.Null(sessions.Touch(Sn, "k1", "192.168.19.50", T0));
        var s = sessions.Get(Sn)!;
        Assert.Equal("k1", s.ConnectionKey);
        Assert.Equal("192.168.19.50", s.RemoteIp);
        Assert.Equal(T0, s.ConnectedAtUtc);
    }

    [Fact]
    public void Keepalive_na_mesma_conexao_mantem_o_inicio_e_avanca_o_visto()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch(Sn, "k1", "192.168.19.50", T0);
        var previous = sessions.Touch(Sn, "k1", "192.168.19.50", T0.AddSeconds(30));
        Assert.Equal("k1", previous!.ConnectionKey);
        var s = sessions.Get(Sn)!;
        Assert.Equal(T0, s.ConnectedAtUtc);
        Assert.Equal(T0.AddSeconds(30), s.LastSeenUtc);
    }

    [Fact]
    public void Reconexao_com_ip_novo_substitui_a_sessao_e_devolve_a_antiga()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch(Sn, "k1", "192.168.19.50", T0);
        var previous = sessions.Touch(Sn, "k2", "192.168.19.77", T0.AddMinutes(5));
        Assert.Equal("192.168.19.50", previous!.RemoteIp);
        var s = sessions.Get(Sn)!;
        Assert.Equal("k2", s.ConnectionKey);
        Assert.Equal("192.168.19.77", s.RemoteIp);
        Assert.Equal(T0.AddMinutes(5), s.ConnectedAtUtc);
    }

    [Fact]
    public void Conexao_fechada_remove_so_o_sn_dela()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch(Sn, "k1", "192.168.19.50", T0);
        sessions.Touch("0000000000000002", "k2", "192.168.19.51", T0);
        Assert.Equal([Sn], sessions.RemoveByConnection("k1"));
        Assert.Null(sessions.Get(Sn));
        Assert.NotNull(sessions.Get("0000000000000002"));
    }

    [Fact]
    public void Conexao_antiga_fechando_depois_da_reconexao_nao_derruba_a_nova()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch(Sn, "k1", "192.168.19.50", T0);
        sessions.Touch(Sn, "k2", "192.168.19.50", T0.AddSeconds(10));
        Assert.Empty(sessions.RemoveByConnection("k1"));
        Assert.Equal("k2", sessions.Get(Sn)!.ConnectionKey);
    }

    [Fact]
    public void Ocioso_so_quem_passou_do_limite()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch(Sn, "k1", "192.168.19.50", T0);
        sessions.Touch("0000000000000002", "k2", "192.168.19.51", T0.AddSeconds(80));
        var idle = sessions.Idle(T0.AddSeconds(100), TimeSpan.FromSeconds(90));
        Assert.Equal(Sn, Assert.Single(idle).SerialNumber);
    }
}

public class PhoneHomeConnectionFactoryTests
{
    private static Controller Controller(ControllerConnectionMode mode) => new()
    {
        Name = "Quarto 5",
        IpAddress = "192.168.19.88",
        Port = 8000,
        SerialNumber = "0000000000000005",
        CommunicationPassword = "FFFFFFFF",
        ConnectionMode = mode,
    };

    [Fact]
    public void Porta_phone_home_sem_conexao_aberta_e_recusada_sem_tocar_a_rede()
    {
        var factory = new ControllerConnectionFactory(phoneHome: new PhoneHomeSessions());
        var ex = Assert.Throws<DeviceCommandException>(() => factory.CreateCommandDetail(Controller(ControllerConnectionMode.TcpServerClient)));
        Assert.Contains("não há conexão dele aberta", ex.Message);
    }

    [Fact]
    public void Porta_phone_home_usa_a_conexao_do_aparelho_e_nao_o_ip_cadastrado()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch("0000000000000005", "conn-key-1", "192.168.19.140", DateTime.UtcNow);
        var factory = new ControllerConnectionFactory(phoneHome: sessions);

        var detail = factory.CreateCommandDetail(Controller(ControllerConnectionMode.TcpServerClient));

        var connector = Assert.IsType<TCPServerClientDetail>(detail.Connector);
        Assert.Equal("conn-key-1", connector.GetKey());
    }

    [Fact]
    public void Porta_em_que_o_servidor_disca_ignora_as_sessoes()
    {
        var sessions = new PhoneHomeSessions();
        sessions.Touch("0000000000000005", "conn-key-1", "192.168.19.140", DateTime.UtcNow);
        var factory = new ControllerConnectionFactory(phoneHome: sessions);

        var detail = factory.CreateCommandDetail(Controller(ControllerConnectionMode.TcpClient));

        Assert.IsNotType<TCPServerClientDetail>(detail.Connector);
    }
}

public class PhoneHomeRulesTests
{
    private static Controller Controller(ControllerConnectionMode mode, string ip = "192.168.19.88") => new()
    {
        Name = "Quarto 5",
        IpAddress = ip,
        SerialNumber = "0000000000000005",
        ConnectionMode = mode,
    };

    [Fact]
    public void Sn_desconhecido() =>
        Assert.Equal(PhoneHomeRules.Outcome.UnknownDevice, PhoneHomeRules.Decide(null, "192.168.19.88"));

    [Fact]
    public void Porta_em_que_o_servidor_disca_nao_tem_o_ip_mudado_pela_conexao() =>
        Assert.Equal(PhoneHomeRules.Outcome.NotPhoneHomeMode,
            PhoneHomeRules.Decide(Controller(ControllerConnectionMode.TcpClient), "192.168.19.140"));

    [Fact]
    public void Mesmo_ip() =>
        Assert.Equal(PhoneHomeRules.Outcome.SameIp,
            PhoneHomeRules.Decide(Controller(ControllerConnectionMode.TcpServerClient), "192.168.19.88"));

    [Fact]
    public void Ip_novo_vindo_do_dhcp() =>
        Assert.Equal(PhoneHomeRules.Outcome.IpChanged,
            PhoneHomeRules.Decide(Controller(ControllerConnectionMode.TcpServerClient), "192.168.19.140"));

    [Fact]
    public void Evento_do_canal_normal_sempre_vale() =>
        Assert.True(PhoneHomeRules.AcceptsPushedEvent(viaPhoneHome: false, ControllerConnectionMode.TcpClient));

    [Fact]
    public void Evento_por_phone_home_de_porta_nesse_modo_vale() =>
        Assert.True(PhoneHomeRules.AcceptsPushedEvent(viaPhoneHome: true, ControllerConnectionMode.TcpServerClient));

    [Fact]
    public void Evento_por_phone_home_de_porta_em_que_o_servidor_disca_e_descartado() =>
        Assert.False(PhoneHomeRules.AcceptsPushedEvent(viaPhoneHome: true, ControllerConnectionMode.TcpClient));

    [Fact]
    public void Evento_por_phone_home_de_sn_desconhecido_e_descartado() =>
        Assert.False(PhoneHomeRules.AcceptsPushedEvent(viaPhoneHome: true, controllerMode: null));
}
