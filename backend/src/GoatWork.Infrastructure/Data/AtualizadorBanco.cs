using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;

namespace GoatWork.Infrastructure.Data;

/// <summary>
/// Ao iniciar a API, deixa um banco criado com uma versão anterior do GoatWork.sql igual ao atual:
/// cria as tabelas e colunas que faltarem. O que já existe é ignorado, então pode rodar sempre.
/// (Faz o mesmo que database/scripts/03-atualizar-banco.sql, inclusive para bancos mais antigos.)
/// </summary>
public static class AtualizadorBanco
{
    private const string CriarSaque = """
        CREATE TABLE saque (
          id_saque              INT UNSIGNED  NOT NULL AUTO_INCREMENT,
          id_trabalhador        INT UNSIGNED  NOT NULL,
          valor                 DECIMAL(12,2) NOT NULL,
          taxa_percentual       DECIMAL(5,2)  NOT NULL DEFAULT 0,
          valor_taxa            DECIMAL(12,2) NOT NULL DEFAULT 0,
          valor_liquido         DECIMAL(12,2) NOT NULL DEFAULT 0,
          tipo_chave            ENUM('CPF','CNPJ','EMAIL','TELEFONE','ALEATORIA') NOT NULL,
          chave_pix             VARCHAR(140)  NOT NULL,
          status                ENUM('SOLICITADO','PAGO','FALHOU') NOT NULL DEFAULT 'SOLICITADO',
          id_transacao_gateway  VARCHAR(100)  NULL,
          data_solicitacao      DATETIME      NOT NULL DEFAULT CURRENT_TIMESTAMP,
          data_conclusao        DATETIME      NULL,
          PRIMARY KEY (id_saque),
          KEY ix_saque_trabalhador (id_trabalhador),
          CONSTRAINT fk_saque_trabalhador FOREIGN KEY (id_trabalhador) REFERENCES trabalhador (id_usuario)
            ON UPDATE CASCADE ON DELETE RESTRICT,
          CONSTRAINT ck_saque_valor CHECK (valor > 0)
        ) ENGINE=InnoDB
        """;

    /// <summary>Tabela, coluna, definição e (opcional) comando que ajusta os dados antigos depois de criar a coluna.</summary>
    private static readonly (string Tabela, string Coluna, string Definicao, string? AjusteDados)[] Colunas =
    {
        // Perfil do profissional e profissional preferido no pedido
        ("trabalhador", "profissao", "VARCHAR(80) NULL", null),
        ("trabalhador", "cidade", "VARCHAR(100) NULL", null),
        ("trabalhador", "valor_referencia", "DECIMAL(12,2) NULL", null),
        ("trabalhador", "unidade_valor", "VARCHAR(20) NULL", null),
        ("trabalhador", "servicos_concluidos", "INT UNSIGNED NOT NULL DEFAULT 0", null),
        ("trabalhador", "total_avaliacoes", "INT UNSIGNED NOT NULL DEFAULT 0", null),
        ("pedido", "id_trabalhador_preferido", "INT UNSIGNED NULL", null),

        // Orçamento no chat (horário e local do serviço)
        ("contrato", "hora_servico", "VARCHAR(10) NULL", null),
        ("contrato", "local_servico", "VARCHAR(255) NULL", null),

        // Cadastro com CNPJ
        ("trabalhador", "tipo_pessoa", "ENUM('FISICA','JURIDICA') NOT NULL DEFAULT 'FISICA'", null),

        // Contador de mensagens novas: conversas antigas começam como lidas
        ("chat", "lida_cliente_ate", "INT UNSIGNED NOT NULL DEFAULT 0",
            "UPDATE chat c SET c.lida_cliente_ate = COALESCE((SELECT MAX(m.id_mensagem) FROM mensagem m WHERE m.id_chat = c.id_chat), 0)"),
        ("chat", "lida_trabalhador_ate", "INT UNSIGNED NOT NULL DEFAULT 0",
            "UPDATE chat c SET c.lida_trabalhador_ate = COALESCE((SELECT MAX(m.id_mensagem) FROM mensagem m WHERE m.id_chat = c.id_chat), 0)"),

        // Motivo da recusa da entrega
        ("entrega", "motivo_rejeicao", "TEXT NULL", null),

        // Taxa de saque por faixa: saques antigos foram transferidos pelo valor cheio
        ("saque", "taxa_percentual", "DECIMAL(5,2) NOT NULL DEFAULT 0", null),
        ("saque", "valor_taxa", "DECIMAL(12,2) NOT NULL DEFAULT 0", null),
        ("saque", "valor_liquido", "DECIMAL(12,2) NOT NULL DEFAULT 0",
            "UPDATE saque SET valor_liquido = valor WHERE valor_liquido = 0")
    };

    public static async Task AtualizarAsync(AppDbContext db)
    {
        var conexao = db.Database.GetDbConnection();
        var abriu = conexao.State != ConnectionState.Open;
        if (abriu) await conexao.OpenAsync();
        try
        {
            // Carteira do trabalhador
            if (!await TabelaExisteAsync(conexao, "saque"))
            {
                await ExecutarAsync(conexao, CriarSaque);
                Avisar("tabela saque criada");
            }

            foreach (var (tabela, coluna, definicao, ajusteDados) in Colunas)
            {
                if (!await TabelaExisteAsync(conexao, tabela) || await ColunaExisteAsync(conexao, tabela, coluna)) continue;

                await ExecutarAsync(conexao, $"ALTER TABLE `{tabela}` ADD COLUMN `{coluna}` {definicao}");
                if (ajusteDados is not null) await ExecutarAsync(conexao, ajusteDados);
                Avisar($"coluna {tabela}.{coluna} criada");

                if (tabela == "pedido" && coluna == "id_trabalhador_preferido")
                {
                    await ExecutarAsync(conexao,
                        "ALTER TABLE pedido ADD KEY ix_pedido_trab_preferido (id_trabalhador_preferido), " +
                        "ADD CONSTRAINT fk_pedido_trab_preferido FOREIGN KEY (id_trabalhador_preferido) " +
                        "REFERENCES trabalhador (id_usuario) ON UPDATE CASCADE ON DELETE SET NULL");
                }
            }

            // A taxa é cobrada só uma vez, no saque: contratos e pagamentos não têm mais taxa de serviço
            if (await TabelaExisteAsync(conexao, "contrato")
                && await ContarAsync(conexao, "SELECT COUNT(*) FROM contrato WHERE taxa_plataforma_perc <> 0") > 0)
            {
                await ExecutarAsync(conexao, "UPDATE contrato SET taxa_plataforma_perc = 0 WHERE taxa_plataforma_perc <> 0");
                await ExecutarAsync(conexao, "UPDATE pagamento SET valor_taxa = 0, valor_liquido = valor_total WHERE valor_taxa <> 0");
                Avisar("taxa de serviço removida dos contratos (a taxa agora é cobrada só no saque)");
            }

            // CNPJ tem 14 dígitos: o campo cpf precisa caber 14 caracteres
            if (await TamanhoColunaAsync(conexao, "usuario", "cpf") is > 0 and < 14)
            {
                await ExecutarAsync(conexao, "ALTER TABLE usuario MODIFY cpf VARCHAR(14) NOT NULL");
                Avisar("coluna usuario.cpf ampliada para 14 caracteres");
            }
        }
        finally
        {
            if (abriu) await conexao.CloseAsync();
        }
    }

    private static void Avisar(string texto) => Console.WriteLine($"[GoatWork] Banco atualizado: {texto}.");

    private static async Task<bool> TabelaExisteAsync(DbConnection conexao, string tabela) =>
        await ContarAsync(conexao,
            "SELECT COUNT(*) FROM information_schema.TABLES WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @tabela",
            ("@tabela", tabela)) > 0;

    private static async Task<bool> ColunaExisteAsync(DbConnection conexao, string tabela, string coluna) =>
        await ContarAsync(conexao,
            "SELECT COUNT(*) FROM information_schema.COLUMNS WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @tabela AND COLUMN_NAME = @coluna",
            ("@tabela", tabela), ("@coluna", coluna)) > 0;

    private static Task<long> TamanhoColunaAsync(DbConnection conexao, string tabela, string coluna) =>
        ContarAsync(conexao,
            "SELECT COALESCE(MAX(CHARACTER_MAXIMUM_LENGTH), 0) FROM information_schema.COLUMNS " +
            "WHERE TABLE_SCHEMA = DATABASE() AND TABLE_NAME = @tabela AND COLUMN_NAME = @coluna",
            ("@tabela", tabela), ("@coluna", coluna));

    private static async Task<long> ContarAsync(DbConnection conexao, string sql, params (string Nome, object Valor)[] parametros)
    {
        await using var cmd = conexao.CreateCommand();
        cmd.CommandText = sql;
        foreach (var (nome, valor) in parametros)
        {
            var p = cmd.CreateParameter();
            p.ParameterName = nome;
            p.Value = valor;
            cmd.Parameters.Add(p);
        }
        var resultado = await cmd.ExecuteScalarAsync();
        return resultado is null or DBNull ? 0 : Convert.ToInt64(resultado);
    }

    private static async Task ExecutarAsync(DbConnection conexao, string sql)
    {
        await using var cmd = conexao.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }
}
