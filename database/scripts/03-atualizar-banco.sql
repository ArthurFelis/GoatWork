-- =====================================================================
-- Atualiza um banco criado com a versão anterior do GoatWork.sql
-- (a que já tinha a carteira do trabalhador).
-- Banco novo? Não precisa: o GoatWork.sql já cria tudo.
-- A API também faz esta atualização sozinha ao iniciar (AtualizadorBanco.cs),
-- então este script só é necessário se você quiser atualizar o banco pelo MySQL Workbench.
-- =====================================================================
USE goatwork;

-- Contador de mensagens novas no chat
ALTER TABLE chat
  ADD COLUMN lida_cliente_ate     INT UNSIGNED NOT NULL DEFAULT 0 AFTER data_abertura,
  ADD COLUMN lida_trabalhador_ate INT UNSIGNED NOT NULL DEFAULT 0 AFTER lida_cliente_ate;

-- Conversas antigas começam como lidas (o contador vale para as próximas mensagens)
UPDATE chat c
   SET c.lida_cliente_ate     = COALESCE((SELECT MAX(m.id_mensagem) FROM mensagem m WHERE m.id_chat = c.id_chat), 0),
       c.lida_trabalhador_ate = COALESCE((SELECT MAX(m.id_mensagem) FROM mensagem m WHERE m.id_chat = c.id_chat), 0);

-- Motivo da recusa da entrega
ALTER TABLE entrega
  ADD COLUMN motivo_rejeicao TEXT NULL AFTER status;

-- Taxa de saque por faixa de valor
ALTER TABLE saque
  ADD COLUMN taxa_percentual DECIMAL(5,2)  NOT NULL DEFAULT 0 AFTER valor,
  ADD COLUMN valor_taxa      DECIMAL(12,2) NOT NULL DEFAULT 0 AFTER taxa_percentual,
  ADD COLUMN valor_liquido   DECIMAL(12,2) NOT NULL DEFAULT 0 AFTER valor_taxa;

-- Saques feitos antes da taxa: o valor transferido foi o valor cheio
UPDATE saque SET valor_liquido = valor WHERE valor_liquido = 0;

-- A taxa é cobrada só uma vez, no saque: contratos e pagamentos ficam sem taxa de serviço
UPDATE contrato  SET taxa_plataforma_perc = 0 WHERE taxa_plataforma_perc <> 0;
UPDATE pagamento SET valor_taxa = 0, valor_liquido = valor_total WHERE valor_taxa <> 0;
