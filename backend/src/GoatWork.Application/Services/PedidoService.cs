using GoatWork.Application.Common;
using GoatWork.Application.DTOs;
using GoatWork.Application.Interfaces;
using GoatWork.Domain.Entities;
using GoatWork.Domain.Enums;
using GoatWork.Domain.Exceptions;
using Microsoft.EntityFrameworkCore;

namespace GoatWork.Application.Services;

public class PedidoService
{
    private readonly IAppDbContext _db;
    private readonly BriefingService _briefings;

    public PedidoService(IAppDbContext db, BriefingService briefings)
    {
        _db = db;
        _briefings = briefings;
    }

    internal IQueryable<Pedido> ComDetalhes() =>
        _db.Pedidos
            .Include(p => p.Categoria)
            .Include(p => p.Briefing)
            .Include(p => p.TrabalhadorPreferido!).ThenInclude(t => t.Usuario)
            .Include(p => p.Convites).ThenInclude(c => c.Trabalhador).ThenInclude(t => t.Usuario)
            .Include(p => p.Convites).ThenInclude(c => c.Chat!).ThenInclude(ch => ch.Contrato);

    /// <summary>Tela "Novo pedido": "Salvar rascunho" ou "Continuar com a IA".</summary>
    public async Task<PedidoDto> CriarAsync(int idCliente, CriarPedidoRequest req)
    {
        await ValidarAsync(req.IdCategoria, req.Descricao);

        int? preferido = null;
        if (req.IdTrabalhador is > 0)
        {
            var existe = await _db.Trabalhadores.AnyAsync(t => t.IdUsuario == req.IdTrabalhador && t.Usuario.Status == StatusUsuario.ATIVO);
            Validacao.Exigir(existe, "Profissional não encontrado.");
            preferido = req.IdTrabalhador;
        }

        var pedido = new Pedido
        {
            IdCliente = idCliente,
            IdCategoria = req.IdCategoria,
            DescricaoInicial = req.Descricao.Trim(),
            IdTrabalhadorPreferido = preferido,
            Status = req.Rascunho ? StatusPedido.RASCUNHO : StatusPedido.EM_BRIEFING,
            DataCriacao = DateTime.Now
        };
        _db.Pedidos.Add(pedido);
        await _db.SaveChangesAsync();

        if (!req.Rascunho) await _briefings.IniciarConversaAsync(pedido.IdPedido);
        return await ObterAsync(idCliente, pedido.IdPedido);
    }

    /// <summary>Continua um rascunho (mesma tela "Novo pedido").</summary>
    public async Task<PedidoDto> AtualizarAsync(int idCliente, int idPedido, AtualizarPedidoRequest req)
    {
        var pedido = await _db.Pedidos.FirstOrDefaultAsync(p => p.IdPedido == idPedido)
                     ?? throw new NaoEncontradoException("Pedido não encontrado.");
        if (pedido.IdCliente != idCliente) throw new AcessoNegadoException();
        Validacao.Exigir(pedido.Status == StatusPedido.RASCUNHO, "Só é possível editar pedidos em rascunho.");
        await ValidarAsync(req.IdCategoria, req.Descricao);

        pedido.IdCategoria = req.IdCategoria;
        pedido.DescricaoInicial = req.Descricao.Trim();
        if (!req.Rascunho) pedido.Status = StatusPedido.EM_BRIEFING;
        await _db.SaveChangesAsync();

        if (!req.Rascunho) await _briefings.IniciarConversaAsync(pedido.IdPedido);
        return await ObterAsync(idCliente, pedido.IdPedido);
    }

    public async Task<List<PedidoDto>> ListarDoClienteAsync(int idCliente)
    {
        var pedidos = await ComDetalhes()
            .Where(p => p.IdCliente == idCliente && p.Status != StatusPedido.CANCELADO)
            .OrderByDescending(p => p.DataCriacao)
            .ToListAsync();
        return pedidos.Select(ParaDto).ToList();
    }

    public async Task<PedidoDto> ObterAsync(int idCliente, int idPedido)
    {
        var p = await ComDetalhes().FirstOrDefaultAsync(x => x.IdPedido == idPedido)
                ?? throw new NaoEncontradoException("Pedido não encontrado.");
        if (p.IdCliente != idCliente) throw new AcessoNegadoException();
        return ParaDto(p);
    }

    /// <summary>
    /// "Excluir pedido": o cliente desiste de um pedido que ainda não virou contrato assinado.
    /// O pedido some da lista dele, as negociações abertas são encerradas (com aviso no chat)
    /// e os orçamentos não assinados são descartados. O histórico continua guardado no banco.
    /// </summary>
    public async Task CancelarAsync(int idCliente, int idPedido)
    {
        var p = await _db.Pedidos
                    .Include(x => x.Convites).ThenInclude(c => c.Chat!).ThenInclude(ch => ch.Contrato)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(x => x.IdPedido == idPedido)
                ?? throw new NaoEncontradoException("Pedido não encontrado.");
        if (p.IdCliente != idCliente) throw new AcessoNegadoException();
        Validacao.Exigir(p.Status is StatusPedido.RASCUNHO or StatusPedido.EM_BRIEFING or StatusPedido.PUBLICADO,
            "Este pedido já tem contrato assinado e não pode ser excluído. Se houver problema, abra uma disputa.");
        Validacao.Exigir(p.Convites.All(c => c.Chat?.Contrato is not { AceiteClienteEm: not null }),
            "Este pedido já tem contrato assinado e não pode ser excluído. Se houver problema, abra uma disputa.");

        p.Status = StatusPedido.CANCELADO;
        foreach (var chat in p.Convites.Select(c => c.Chat).OfType<Chat>())
        {
            if (chat.Contrato is not null) _db.Contratos.Remove(chat.Contrato);
            if (chat.Status != StatusChat.ABERTO) continue;
            chat.Status = StatusChat.FECHADO;
            _db.Mensagens.Add(new Mensagem
            {
                IdChat = chat.IdChat,
                IdRemetente = idCliente,
                Conteudo = "O cliente excluiu este pedido. A negociação foi encerrada.",
                DataHora = DateTime.Now
            });
        }
        await _db.SaveChangesAsync();
    }

    private async Task ValidarAsync(int idCategoria, string? descricao)
    {
        Validacao.Exigir(await _db.Categorias.AnyAsync(c => c.IdCategoria == idCategoria), "Escolha a categoria do serviço.");
        Validacao.Exigir(!string.IsNullOrWhiteSpace(descricao) && descricao.Trim().Length >= 10, "Conte em poucas palavras o que você precisa.");
        Validacao.Exigir(descricao!.Length <= 2000, "A descrição pode ter no máximo 2000 caracteres.");
    }

    public static PedidoDto ParaDto(Pedido p)
    {
        var aceito = p.Convites.FirstOrDefault(c => c.Status == StatusConvite.ACEITO && c.Chat != null);
        return new PedidoDto(
            p.IdPedido,
            Texto.NumeroPedido(p.IdPedido),
            Texto.TituloPedido(p.DescricaoInicial),
            p.DescricaoInicial,
            p.IdCategoria,
            p.Categoria.Nome,
            p.Status.ToString(),
            p.DataCriacao,
            p.IdTrabalhadorPreferido,
            p.TrabalhadorPreferido?.Usuario.Nome,
            aceito?.Chat?.IdChat,
            aceito?.Trabalhador.Usuario.Nome,
            aceito?.Chat?.Contrato?.IdContrato,
            p.Briefing is not null,
            p.Convites.Count(c => c.Status == StatusConvite.ACEITO && c.Chat is { Status: StatusChat.ABERTO }),
            p.Convites.Count(c => c.Chat?.Contrato is not null));
    }

    /// <summary>
    /// Tela "Comparar ofertas": todas as negociações do pedido, com o orçamento de cada profissional.
    /// </summary>
    public async Task<OfertasPedidoDto> OfertasAsync(int idCliente, int idPedido)
    {
        var p = await ComDetalhes()
                    .Include(x => x.Convites).ThenInclude(c => c.Chat!).ThenInclude(ch => ch.Mensagens)
                    .AsSplitQuery()
                    .FirstOrDefaultAsync(x => x.IdPedido == idPedido)
                ?? throw new NaoEncontradoException("Pedido não encontrado.");
        if (p.IdCliente != idCliente) throw new AcessoNegadoException();

        var ofertas = p.Convites
            .Where(c => c.Status == StatusConvite.ACEITO && c.Chat is not null)
            .Select(c =>
            {
                var chat = c.Chat!;
                var t = c.Trabalhador;
                var ct = chat.Contrato;
                var situacao = ct is { Status: StatusContrato.CANCELADO } ? "ENCERRADA"
                    : ct is { AceiteClienteEm: not null } ? "CONTRATADA"
                    : ct is not null ? "ORCAMENTO_RECEBIDO"
                    : chat.Status == StatusChat.ABERTO ? "EM_NEGOCIACAO" : "ENCERRADA";
                var ultima = chat.Mensagens.Count == 0 ? chat.DataAbertura : chat.Mensagens.Max(m => m.DataHora);
                return new OfertaDto(
                    chat.IdChat,
                    t.IdUsuario,
                    t.Usuario.Nome,
                    Texto.Iniciais(t.Usuario.Nome),
                    t.Profissao,
                    t.NotaMedia,
                    t.ServicosConcluidos,
                    t.Verificado,
                    situacao,
                    ct?.IdContrato,
                    ct?.Numero,
                    ct?.ValorAcordado,
                    ct?.PrazoEntrega,
                    ct?.HoraServico,
                    ct?.LocalServico,
                    ultima);
            })
            // orçamentos primeiro (do menor para o maior valor), depois as negociações sem orçamento
            .OrderBy(o => o.Situacao == "ENCERRADA")
            .ThenBy(o => o.Valor is null)
            .ThenBy(o => o.Valor)
            .ThenByDescending(o => o.UltimaAtividade)
            .ToList();

        return new OfertasPedidoDto(ParaDto(p), ofertas);
    }
}
