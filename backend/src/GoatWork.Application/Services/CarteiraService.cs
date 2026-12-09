using System.Text.RegularExpressions;
using GoatWork.Application.Common;
using GoatWork.Application.DTOs;
using GoatWork.Application.Interfaces;
using GoatWork.Domain.Entities;
using GoatWork.Domain.Enums;
using GoatWork.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace GoatWork.Application.Services;

/// <summary>
/// Tela "Minha carteira" do trabalhador.
/// Saldo disponível = valores líquidos LIBERADOS dos contratos − saques (pagos ou em processamento).
/// O que ainda está EM_CUSTODIA aparece como "a receber", mas não pode ser sacado.
/// </summary>
public class CarteiraService
{
    private readonly IAppDbContext _db;
    private readonly IPagamentoGateway _gateway;
    private readonly PlataformaOptions _plataforma;

    public CarteiraService(IAppDbContext db, IPagamentoGateway gateway, PlataformaOptions plataforma)
    {
        _db = db;
        _gateway = gateway;
        _plataforma = plataforma;
    }

    public async Task<CarteiraDto> ObterAsync(int idTrabalhador)
    {
        var trabalhador = await _db.Trabalhadores.Include(t => t.Usuario).FirstOrDefaultAsync(t => t.IdUsuario == idTrabalhador)
                          ?? throw new NaoEncontradoException("Trabalhador não encontrado.");

        var pagamentos = await _db.Pagamentos
            .Include(p => p.Contrato).ThenInclude(c => c.Chat).ThenInclude(ch => ch.Convite).ThenInclude(cv => cv.Pedido)
            .Where(p => p.Contrato.Chat.Convite.IdTrabalhador == idTrabalhador
                        && (p.Status == StatusPagamento.LIBERADO || p.Status == StatusPagamento.EM_CUSTODIA))
            .ToListAsync();
        var saques = await _db.Saques.Where(s => s.IdTrabalhador == idTrabalhador).ToListAsync();

        var recebido = pagamentos.Where(p => p.Status == StatusPagamento.LIBERADO).Sum(p => p.ValorLiquido);
        var custodia = pagamentos.Where(p => p.Status == StatusPagamento.EM_CUSTODIA).Sum(p => p.ValorLiquido);
        var sacado = saques.Where(s => s.Status != StatusSaque.FALHOU).Sum(s => s.Valor);

        var movimentos = new List<MovimentacaoDto>();
        foreach (var p in pagamentos)
        {
            var servico = Texto.TituloPedido(p.Contrato.Chat.Convite.Pedido.DescricaoInicial);
            movimentos.Add(p.Status == StatusPagamento.LIBERADO
                ? new MovimentacaoDto("ENTRADA", $"Contrato {p.Contrato.Numero} · {servico}", p.ValorLiquido,
                    p.DataLiberacao ?? p.DataPagamento ?? DateTime.Now, "LIBERADO", null, null, null)
                : new MovimentacaoDto("A_RECEBER", $"Contrato {p.Contrato.Numero} · {servico}", p.ValorLiquido,
                    p.DataPagamento ?? DateTime.Now, "EM_CUSTODIA", null, null, null));
        }
        movimentos.AddRange(saques.Select(s => new MovimentacaoDto("SAQUE",
            $"Saque via Pix · {NomeTipo(s.TipoChave)} {MascararChave(s.TipoChave, s.ChavePix)}",
            -s.Valor, s.DataSolicitacao, s.Status.ToString(), s.IdSaque, s.ValorTaxa, s.ValorLiquido)));

        var juridica = trabalhador.TipoPessoa == TipoPessoa.JURIDICA;
        return new CarteiraDto(
            recebido - sacado,
            custodia,
            recebido,
            sacado,
            _plataforma.SaqueMinimo,
            TaxaSaque.Faixas.Select(f => new FaixaTaxaSaqueDto(f.Ate, f.Percentual)).ToList(),
            juridica ? "CNPJ" : "CPF",
            trabalhador.Usuario.Cpf,
            movimentos.OrderByDescending(m => m.Data).ToList());
    }

    /// <summary>"Retirar": transfere o valor para a chave Pix informada.</summary>
    public async Task<CarteiraDto> SacarAsync(int idTrabalhador, SacarRequest req)
    {
        if (!Enum.TryParse<TipoChavePix>(req.TipoChave, true, out var tipo))
            throw new RegraNegocioException("Escolha o tipo da chave Pix.");
        var chave = NormalizarChave(tipo, req.Chave);
        var valor = Math.Round(req.Valor, 2);

        var carteira = await ObterAsync(idTrabalhador);
        Validacao.Exigir(valor >= _plataforma.SaqueMinimo, $"O valor mínimo para saque é {Texto.Moeda(_plataforma.SaqueMinimo)}.");
        Validacao.Exigir(valor <= carteira.Disponivel, $"Saldo insuficiente. Disponível: {Texto.Moeda(carteira.Disponivel)}.");

        // Taxa de saque por faixa: o saldo é debitado do valor cheio e a conta recebe o líquido
        var (percentual, taxa, liquido) = TaxaSaque.Calcular(valor);

        var saque = new Saque
        {
            IdTrabalhador = idTrabalhador,
            Valor = valor,
            TaxaPercentual = percentual,
            ValorTaxa = taxa,
            ValorLiquido = liquido,
            TipoChave = tipo,
            ChavePix = chave,
            Status = StatusSaque.SOLICITADO,
            DataSolicitacao = DateTime.Now
        };
        _db.Saques.Add(saque);
        await _db.SaveChangesAsync(); // reserva o valor antes de chamar o gateway

        var resultado = await _gateway.TransferirPixAsync(NumeroComprovante(saque.IdSaque), liquido, tipo.ToString(), chave);
        saque.Status = resultado.Aprovado ? StatusSaque.PAGO : StatusSaque.FALHOU;
        saque.IdTransacaoGateway = resultado.IdTransacao;
        saque.DataConclusao = DateTime.Now;
        await _db.SaveChangesAsync();

        if (!resultado.Aprovado)
            throw new RegraNegocioException(resultado.Mensagem ?? "Não foi possível concluir o saque. O valor voltou para o seu saldo.");
        return await ObterAsync(idTrabalhador);
    }

    public static string NumeroComprovante(int idSaque) => $"SAQUE-{idSaque:D6}";

    /// <summary>Comprovante em PDF de um saque concluído (botão "PDF" no extrato).</summary>
    public async Task<(byte[] Pdf, string NomeArquivo)> ComprovanteAsync(int idTrabalhador, int idSaque)
    {
        var saque = await _db.Saques
                        .Include(s => s.Trabalhador).ThenInclude(t => t.Usuario)
                        .FirstOrDefaultAsync(s => s.IdSaque == idSaque)
                    ?? throw new NaoEncontradoException("Saque não encontrado.");
        if (saque.IdTrabalhador != idTrabalhador) throw new AcessoNegadoException();
        Validacao.Exigir(saque.Status == StatusSaque.PAGO, "O comprovante só fica disponível para saques concluídos.");

        var usuario = saque.Trabalhador.Usuario;
        var juridica = saque.Trabalhador.TipoPessoa == TipoPessoa.JURIDICA;
        var documento = juridica
            ? MascararChave(TipoChavePix.CNPJ, usuario.Cpf)
            : MascararChave(TipoChavePix.CPF, usuario.Cpf);
        var numero = NumeroComprovante(saque.IdSaque);
        var data = saque.DataConclusao ?? saque.DataSolicitacao;

        var pdf = new PdfSimples();
        // Faixa do topo
        pdf.Retangulo(0, 752, 595, 90, PdfSimples.Azul);
        pdf.Retangulo(0, 748, 595, 4, PdfSimples.Laranja);
        pdf.Texto(40, 800, 24, "GoatWork", negrito: true, cor: PdfSimples.Branco);
        pdf.Texto(40, 778, 11, "Comprovante de saque via Pix", cor: PdfSimples.CinzaClaro);
        pdf.Texto(390, 800, 10, "Nº do comprovante", cor: PdfSimples.CinzaClaro);
        pdf.Texto(390, 784, 13, numero, negrito: true, cor: PdfSimples.Branco);

        // Destaque
        pdf.Texto(40, 708, 12, "Valor transferido", cor: PdfSimples.Cinza);
        pdf.Texto(40, 680, 28, Texto.Moeda(saque.ValorLiquido), negrito: true, cor: PdfSimples.Marrom);
        pdf.Texto(40, 660, 10, $"Saque realizado em {data:dd/MM/yyyy} às {data:HH:mm:ss}", cor: PdfSimples.Cinza);

        // Detalhes
        var linhas = new (string Rotulo, string Valor)[]
        {
            ("Valor retirado do saldo", Texto.Moeda(saque.Valor)),
            ($"Taxa de saque ({saque.TaxaPercentual.ToString("0.##", Texto.PtBr)}%)", "- " + Texto.Moeda(saque.ValorTaxa)),
            ("Valor transferido", Texto.Moeda(saque.ValorLiquido)),
            ("Beneficiário", usuario.Nome),
            (juridica ? "CNPJ" : "CPF", documento),
            ("Chave Pix", $"{NomeTipo(saque.TipoChave)} {MascararChave(saque.TipoChave, saque.ChavePix)}"),
            ("Data e hora", data.ToString("dd/MM/yyyy HH:mm:ss", Texto.PtBr)),
            ("Situação", "Concluído"),
            ("ID da transação", saque.IdTransacaoGateway ?? "-")
        };
        var y = 616;
        pdf.Texto(40, y + 8, 13, "Detalhes do saque", negrito: true, cor: PdfSimples.Azul);
        y -= 18;
        foreach (var (rotulo, valor) in linhas)
        {
            pdf.Linha(40, y + 18, 555, y + 18, PdfSimples.Borda);
            pdf.Texto(40, y, 11, rotulo, cor: PdfSimples.Cinza);
            pdf.Texto(250, y, 11, valor, negrito: true, cor: PdfSimples.Escuro);
            y -= 30;
        }
        pdf.Linha(40, y + 18, 555, y + 18, PdfSimples.Borda);

        // Rodapé
        pdf.Texto(40, 90, 9, "O valor foi debitado do saldo da carteira GoatWork e enviado para a chave Pix informada.", cor: PdfSimples.Cinza);
        pdf.Texto(40, 76, 9, "A taxa de saque segue a tabela por faixa de valor exibida na página Minha carteira.", cor: PdfSimples.Cinza);
        if ((saque.IdTransacaoGateway ?? string.Empty).StartsWith("sim_", StringComparison.Ordinal))
            pdf.Texto(40, 56, 9, "Ambiente de testes: transferência processada pelo gateway simulado, sem movimentação bancária real.", cor: PdfSimples.Laranja);
        pdf.Texto(40, 36, 8, $"Emitido em {DateTime.Now:dd/MM/yyyy HH:mm} · {numero}", cor: PdfSimples.Cinza);

        return (pdf.Gerar(), $"comprovante-{numero.ToLowerInvariant()}.pdf");
    }

    private static string NormalizarChave(TipoChavePix tipo, string? chave)
    {
        var c = (chave ?? string.Empty).Trim();
        switch (tipo)
        {
            case TipoChavePix.CPF:
                Validacao.Exigir(Validacao.CpfValido(c), "Chave Pix inválida: informe um CPF válido.");
                return Validacao.SoDigitos(c);
            case TipoChavePix.CNPJ:
                Validacao.Exigir(Validacao.CnpjValido(c), "Chave Pix inválida: informe um CNPJ válido.");
                return Validacao.SoDigitos(c);
            case TipoChavePix.EMAIL:
                Validacao.Exigir(Validacao.EmailValido(c) && c.Length <= 77, "Chave Pix inválida: informe um e-mail válido.");
                return c.ToLowerInvariant();
            case TipoChavePix.TELEFONE:
                var d = Validacao.SoDigitos(c);
                if (d.Length == 13 && d.StartsWith("55")) d = d[2..];
                Validacao.Exigir(d.Length is 10 or 11, "Chave Pix inválida: informe o celular com DDD.");
                return "+55" + d;
            default:
                Validacao.Exigir(Regex.IsMatch(c, "^[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}$"),
                    "Chave Pix inválida: a chave aleatória tem 36 caracteres (ex.: 123e4567-e89b-12d3-a456-426614174000).");
                return c.ToLowerInvariant();
        }
    }

    private static string NomeTipo(TipoChavePix t) => t switch
    {
        TipoChavePix.EMAIL => "e-mail",
        TipoChavePix.TELEFONE => "celular",
        TipoChavePix.ALEATORIA => "chave aleatória",
        _ => t.ToString()
    };

    /// <summary>Mostra só parte da chave no histórico (ex.: ***.456.789-**, ca***@gmail.com).</summary>
    public static string MascararChave(TipoChavePix tipo, string chave) => tipo switch
    {
        TipoChavePix.CPF when chave.Length == 11 => $"***.{chave[3..6]}.{chave[6..9]}-**",
        TipoChavePix.CNPJ when chave.Length == 14 => $"**.{chave[2..5]}.{chave[5..8]}/****-**",
        TipoChavePix.EMAIL when chave.IndexOf('@') > 2 => chave[..2] + "***" + chave[chave.IndexOf('@')..],
        TipoChavePix.TELEFONE when chave.Length >= 8 => "(**) *****-" + chave[^4..],
        TipoChavePix.ALEATORIA when chave.Length > 8 => chave[..8] + "…",
        _ => "***"
    };
}
