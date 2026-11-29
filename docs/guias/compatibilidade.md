# Política de compatibilidade

Situação: versão em pt-BR do [`compatibility.md`](../operations/compatibility.md) (RNF-017, DEC-157). Política
publicada (RNF-011, DEC-45, DEC-46, DEC-88, DEC-89).

## Plataformas suportadas

O produto v1 é para Windows Server 2019, 2022 e 2025 no próprio datacenter. Cada versão deixa de ser suportada
na data de fim de suporte da Microsoft (DEC-45). O Windows Server 2022 e o 2025 são os alvos oficiais de CI. O
Windows Server 2019 não tem CI automatizado; os mantenedores aceitaram esse risco na DEC-87. Linux é uma
plataforma de desenvolvimento e não dá nenhuma garantia sobre isolamento, serviços, firewall, CNG, DPAPI ou
pipes nomeados do Windows.

## Versões do produto

Os marcos 0.x são pré-lançamentos sem garantia de compatibilidade (DEC-46). As versões 0.1 a 0.5 correspondem
aos marcos M3 a M7; o M8 é uma candidata a v1. Uma versão planejada não é uma tag publicada.

A partir da 1.0, mantenha a compatibilidade com as duas versões menores anteriores por pelo menos seis meses
(DEC-46). Publique as descontinuações e as instruções de migração antes de remover um contrato suportado.
Registre nas notas de versão as versões afetadas e a data mais cedo de remoção. Teste uma rota descontinuada
pelo CA-017.5. Não prometa migrações de banco para trás: as atualizações migram para a frente depois de um
backup (RNF-010).

## Contratos públicos

A API HTTP pública usa `/api/v1`; a sua fonte legível por máquina é o [OpenAPI](../api/openapi.yaml). A
interface web, a CLI e as integrações usam essa API (RF-017). Versione o protocolo do agente separadamente,
como `automatrpa.agent.v1`, e o protocolo de administração local como `automatrpa.admin.v1`. Dentro de uma
versão de protocolo, preserve os números de campo, os tipos e os valores de enum publicados. Nunca reutilize o
número de um campo removido. Fixe cada acréscimo compatível nos testes da superfície do protocolo. Use um
pacote de protocolo novo para uma mudança incompatível. Um agente abaixo da versão mínima configurada é
recusado (CA-012.2, DEC-92).

Os schemas de fluxo, de tipo de passo, de valores tipados e do protocolo de passo têm os seus próprios
identificadores versionados em `schemas/`. Mantenha os validadores e os diagnósticos compartilhados pela CLI,
pelo core e pela IDE (ADR-005, ADR-011). Os tipos de passo são versões imutáveis: mudar o código ou um manifesto
produz outra versão e outro hash de conteúdo. Documente explicitamente as mudanças em códigos de erro e ações de
auditoria junto com a rota que as introduz.

## Evidências de versão

Cada relatório de marco registra as versões de sistema operacional testadas, as mudanças de contrato, as
migrações, a cobertura medida, os endereços das execuções de CI, os riscos conhecidos e a validação humana
ainda pendente. Nunca deduza resultados do Windows a partir de testes em Linux.
