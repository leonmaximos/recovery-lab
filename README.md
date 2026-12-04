# RecoveryLab

Aplicação desktop em C# e WPF que analisa a MFT de volumes NTFS e tenta recuperar arquivos excluídos.

## Executar a versão pronta

1. Na aba **Releases** do GitHub, baixe [`RecoveryLab.exe`](https://github.com/leonmaximos/recovery-lab/releases/latest/download/RecoveryLab.exe) na lista de arquivos (**Assets**). A versão publicada é para Windows x64.
2. Clique com o botão direito em `RecoveryLab.exe` e escolha **Executar como administrador**. O executável já inclui o runtime do .NET.

## Executar a partir do código-fonte

No Windows, instale o [SDK do .NET 10](https://dotnet.microsoft.com/download/dotnet/10.0). Abra o PowerShell como administrador na pasta do projeto e execute:

```powershell
dotnet run --project .\RecoveryLab.csproj
```

Para gerar o executável autocontido para Windows x64, use o perfil de publicação incluído:

```powershell
dotnet publish .\RecoveryLab.csproj -p:PublishProfile=FolderProfile
```

O executável é gerado em `bin/publish/win-x64/`.

## Consultar o código

Abra a pasta do projeto no VS Code ou navegue pelos arquivos diretamente no GitHub. Se usar o Visual Studio, você pode abrir a solução `RecoveryLab.slnx` para carregar o projeto.

## Usar a ferramenta

Selecione um volume **NTFS** e clique em **Iniciar análise**. Escolha um candidato e clique em **Recuperar arquivo** para salvar a cópia em outro volume local, como um pendrive. A recuperação depende de os dados originais ainda estarem legíveis.
