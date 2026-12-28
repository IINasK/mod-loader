# Armazenamento de sincronizações e testes locais

## Recebimento

Em uma instalação limpa o Loader preenche os arquivos ausentes. Se um arquivo diferente aparecer durante o download, a instalação para antes de substituí-lo. Retomar permite revisar essa mudança.

O backup de substituições começa desmarcado. Quando solicitado, um único ZIP contém apenas as versões locais substituídas. Depois de gravar a instalação, o Loader aposenta os backups P2P que ele próprio gerenciava para o mesmo destino e a mesma área de recibos. Uma falha durante a troca conserva o backup anterior. Uma execução sem substituição não cria um ZIP. Restaurar consome o backup e preserva arquivos adicionados do zero e mods removidos posteriormente. Os backups antigos sem indicação de gerenciamento permanecem intactos.

O diário temporário de uma instalação interrompida é necessário para retomar ou reverter a operação. Um original usado na desinstalação pode ser compartilhado por vários recibos. Só pode ser liberado quando o último deles o dispensar. A seleção de extras do receptor continua independente.

## Desenvolvimento

Use PowerShell 7.2 ou superior na raiz do repositório. Antes de rodar os testes, mantenha as pastas T e Auditoria dentro do projeto. O executável, os auxiliares e as dependências devem estar preparados localmente. Para as simulações que usam FixtureGame.exe e FixtureUnsupported.exe, os dois ficam na pasta imediatamente acima da pasta do executável.

```powershell
./Instalador/Setup/testar-p2p-local.ps1 -Aplicativo $app
./Instalador/Setup/testar-p2p-local.ps1 -Aplicativo $app -Syncthing $helper -Testes p2p-clean,p2p-sync,p2p-wan
./Instalador/Setup/conferir-instaladores.ps1
```

Cada teste usa uma pasta temporária própria em T com identificação da execução e dos processos. O executor tenta limpá-la ao terminar, inclusive após falha ou tempo limite. A próxima execução procura resíduos identificados. Pastas com processos ativos, links ou identificação duvidosa ficam para revisão. O único resumo em Auditoria/p2p-testes-locais.json é substituído a cada bateria. Guarda nome, duração, código de saída e situação da limpeza. Chamadas diretas a --self-test não usam este executor.

A conferência de instaladores antigos é somente leitura por padrão. Em uma árvore de trabalho secundária, -ProjetoPrincipal seleciona o repositório principal. A opção -ExcluirDuplicados exige aprovação e compara por SHA-256 os dois nomes produzidos pelo empacotamento na mesma pasta Release. Preserva o instalador de distribuição, o pacote de atualização, o manifesto, outros checkouts e versões de conteúdo diferente. A operação não altera o GitHub nem as instalações do Windows.
