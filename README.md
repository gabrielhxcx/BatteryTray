# BatteryTray

Mostra na bandeja do Windows a bateria de dispositivos sem fio (dongle USB próprio ou Bluetooth). Um ícone por dispositivo, com a porcentagem desenhada no próprio ícone.

Código aberto (licença MIT): um arquivo C# só, sem dependências, sem internet e sem telemetria. O programa só lê os receptores USB e grava a configuração dele.

## Dispositivos

| Dispositivo | Receptor | Como lê |
|---|---|---|
| Headset Corsair Virtuoso RGB | Slipstream `1B1C:0A42` | Protocolo Bragi: GET propriedade `0x0F` (nível ÷10) e `0x10` (1 carregando, 2 descarregando, 3 cheia) no alvo `0x09` |
| Mouse Redragon Storm Pro M808-KS | Compx `25A7:FA07` | Feature `0x08` `08 04 00… 49` → resposta Input `0x09`, byte 6 = nível 0–10 (×10%), byte 7 = cabo |
| Teclado Redragon K618 | Bluetooth LE "BT5.0 KB" (modo BT1) | Lê a porcentagem que o próprio Windows guarda (propriedade `{104EA319-…},2` do dispositivo `BTHLE`) |
| Controle PS4 DualShock 4 | Bluetooth ou cabo (`054C:05C4` / `054C:09CC`) | Só escuta o relatório que o controle já manda: Bluetooth `0x11` byte 32, cabo `0x01` byte 30 (nível em 4 bits, bit `0x10` = cabo) |
| AirPods e fones Beats com chip da Apple | Bluetooth | Escuta o anúncio Bluetooth LE que o próprio fone transmite (fabricante `0x004C`, tipo `0x07`): nível dos dois fones e do estojo, em passos de 10%. Testado com AirPods 3 (`004C:2013`) |
| Outros dispositivos Bluetooth LE | Qualquer um pareado que informe bateria (fone, mouse, caneta…) | Igual ao teclado: a porcentagem que o Windows já guarda. Aparecem sozinhos na primeira leitura em que informam bateria |

### Cabo ligado ou retirado: aparece em cerca de 1 segundo
Mouse, headset e controle de PS4 informam se estão no cabo. Além da leitura completa (a cada 30 segundos, por padrão), o BatteryTray consulta só esses três a cada meio segundo. Uma mudança só aparece se duas leituras seguidas concordarem. Com o dispositivo dormindo, ou com o PC sem uso há 2 minutos, a consulta passa a ser a cada 5 segundos, para ele poder descansar. O teclado não informa o cabo (veja abaixo): o nível dele é olhado a cada 5 segundos, e a carga aparece num degrau de subida que fica 2 minutos sem cair. Os AirPods avisam sozinhos.

### Teclado K618: só no modo BT1
A bateria só aparece com o teclado no modo **BT1 (FN+1)**. Nesse modo ele é Bluetooth LE e informa a bateria pelo serviço padrão (GATT `0x180F`). O Windows lê esse valor sozinho, e é o mesmo número que aparece em Configurações > Bluetooth. O BatteryTray só consulta esse valor e não envia nada ao teclado.

O nível vem da tensão da bateria e oscila: cai com o teclado em uso e se recupera quando ele descansa (perto do fim, já foi de 20% para 40% em 30 segundos). Por isso o painel e os avisos usam a **menor leitura das últimas 12 horas, desde a última recarga**, que pode ficar abaixo do número do Windows. Uma subida de 30 pontos ou mais conta como recarga e vale na hora. Subidas menores, em degraus seguidos, também contam. O Windows não informa o cabo do teclado pelo Bluetooth, e no modo BT1 o cabo também não aparece como aparelho USB: ele só carrega. Por isso "carregando" é deduzido da subida. Um degrau acima do maior nível dos 45 minutos anteriores que fica 2 minutos sem cair já mostra "Carregando" (no cabo o nível sobe e não volta; o vaivém da tensão sobe e cai de novo em menos de 2 minutos). No cabo o teclado informa a mais e chega a 100% em minutos, antes de encher, por isso a porcentagem mostrada parte do nível de antes do cabo e sobe pelo ritmo de carga, marcada como estimada, até 99% e nunca acima da leitura. Ao tirar o cabo o nível cai, o "Carregando" some e volta a valer a leitura. O nível do teclado é olhado a cada 5 segundos, sem falar com ele: é só a propriedade que o Windows já guarda.

Nos outros modos a bateria não chega ao PC:
- **BT3**: Bluetooth clássico ("BT3.0 Keyboard"), sem bateria.
- **2.4G**: receptor `25A7:FA70` (detalhes abaixo).
- **USB**: cabo.

Fora do BT1, o painel mostra a última leitura feita no BT1, com o horário.

### Por que o modo 2.4G não mostra a bateria
O receptor `25A7:FA70` não manda a bateria para o PC:
- Não existe o canal de 17 bytes que o mouse usa.
- O único canal de comando (feature `0x06`, 8 bytes) só devolve o eco do comando enviado.
- Nada chega ao PC quando o teclado liga, desliga ou digita.

O software oficial só enxerga o teclado no cabo (FN+5, modo USB `258A:0049`). No modo sem fio, o único indicador é o LED da tecla **M**: verde com bateria boa, piscando com bateria baixa.

**Escuta passiva (opcional):** com a opção **Escutar o receptor 2.4G do teclado (log)** marcada no menu, o BatteryTray grava em `%APPDATA%\BatteryTray\teclado-log.txt` tudo o que o receptor do teclado mandar pelos canais do fabricante. Ela vem desligada.
- Só lê: nunca envia nada ao teclado.
- As teclas que você digita não passam por esses canais e não são registradas.
- O log fica limitado a 1 MB.

A ideia é descobrir se o teclado avisa o receptor quando a bateria fica baixa (LED do M piscando). Se aparecerem linhas além de "escuta iniciada", esse é o sinal.

Se você descobrir o comando, abra uma *issue* ou um *pull request*.

### Controle PS4: precisa do relatório completo
Pelo Bluetooth, o controle começa mandando um relatório curto (`0x01`), sem a bateria. O relatório completo (`0x11`) só aparece depois que algum programa o pede, como Steam, DS4Windows ou um jogo. O BatteryTray não faz esse pedido: trocar o formato pode atrapalhar jogos que esperam o relatório curto. Se o painel mostrar "Conectado, sem dado de bateria", abra o Steam ou o DS4Windows uma vez com o controle ligado.

### AirPods: como a bateria aparece
O Windows não recebe a bateria dos AirPods, por isso ela não aparece nem em Configurações > Bluetooth. O próprio fone, porém, anuncia o nível por Bluetooth LE a cada poucos segundos, e o BatteryTray escuta esses anúncios.
- Só escuta enquanto os AirPods estão **conectados a este PC**, e não envia nada a eles.
- A porcentagem é a do fone com menos bateria entre os que estão em uso. O nível de cada um aparece ao lado.
- O **estojo** só informa o nível com um fone dentro ou com a tampa aberta. Depois disso, o painel mostra o último nível visto, com o horário.
- O anúncio diz o modelo, mas não de quem é o fone. Se alguém ao lado usar AirPods do mesmo modelo, o BatteryTray fica com o sinal mais forte, e a leitura pode se confundir.

## Baixar
O `BatteryTray.exe` pronto fica na página de [Releases](../../releases). Ele é compilado pelo GitHub Actions a partir do código daquela versão, e o SHA256 vem junto, no arquivo `BatteryTray.exe.sha256`.

## Compilar você mesmo
Não precisa instalar nada: o compilador C# já vem no Windows.

```powershell
powershell -ExecutionPolicy Bypass -File build.ps1
```

O script gera o `BatteryTray.exe` e imprime o SHA256 dele, para você conferir com o arquivo que baixou.

| Arquivo | Para que serve |
|---|---|
| `BatteryTray.cs` | Todo o programa |
| `app.manifest` | Diz ao Windows que o programa roda sem pedir administrador |
| `BatteryTray.ico` / `make-icon.ps1` | Ícone do .exe e o script que o desenha |
| `build.ps1` | Compila |
| `gerar-vozes.ps1` | Grava os áudios dos avisos falados |

## Uso
- **Clique esquerdo** em um ícone, ou **Ctrl+Alt+B** de qualquer lugar, abre um painel com os dispositivos conectados.
- O painel mostra, para cada dispositivo:
  - a bateria nas últimas 24 h, num gráfico pequeno;
  - o tempo estimado ("≈ 6 h restantes" ou "cheio em ≈ 40 min"), calculado pelo próprio histórico depois de uns 20 minutos de uso.
- **Arraste o painel** para onde quiser: a posição fica salva. "Voltar o painel para o canto" desfaz.
- Ao conectar ou desconectar um dispositivo, a leitura é refeita na hora, sem esperar o intervalo.
- Dispositivo desligado ou desconectado some da bandeja e do painel, e volta sozinho quando reconecta. Se todos estiverem desconectados, fica um ícone só, para o menu continuar acessível.
- **Clique direito** abre o menu:
  - atualizar agora
  - painel sempre na frente: deixa o painel aberto por cima de todos os programas, sem sumir ao clicar fora; clique de novo para desligar
  - tema: Clássico (segue o claro/escuro do Windows) ou Terminal em verde, azul, vermelho, cinza, branco ou roxo
  - temas com fundo transparente ou diferente: Vidro (acrílico, desfoca o que está atrás), Flutuante (sem fundo, só texto e barras com contorno), Neon cyberpunk, Anéis (um medidor redondo colorido por dispositivo, sem fundo, com raio quando está carregando), Pastel claro, Synthwave, Retrô 95 (janela estilo Windows 95), Caderno (folha pautada com marca-texto), Pixel 8-bit (corações no lugar da barra), HUD (sem fundo, cantos de mira e barra segmentada) e Pilhas (uma pilha em pé por dispositivo)
  - bateria baixa (20% ou menos, fora da tomada) aparece em vermelho ou laranja em todos os temas
  - dispositivos: para cada um, mostrar ou esconder, a partir de quantos % avisar (30, 20, 15, 10 ou nunca) e mover para cima ou para baixo
  - um ícone só na bandeja: mostra só o dispositivo com menos bateria; passe o mouse para ver todos
  - intervalo de leitura (10 s a 5 min)
  - avisos de bateria baixa: um aviso por faixa (30, 20, 15, 10 e 5%, a partir do limite de cada dispositivo), nunca enquanto carrega
  - aviso de carga completa: quando um dispositivo que estava carregando chega a 100%
  - falar os avisos em voz alta (ex.: "Mouse com 15% de bateria"), veja [Voz dos avisos](#voz-dos-avisos)
  - testar a voz do aviso
  - atalho Ctrl+Alt+B (pode desligar se outro programa usar a mesma tecla)
  - escutar o receptor 2.4G do teclado (log), veja [Por que o modo 2.4G não mostra a bateria](#por-que-o-modo-24g-não-mostra-a-bateria)
  - iniciar com o Windows
  - sair
- `BatteryTray.exe --test` imprime as leituras no console (cmd ou PowerShell) de onde foi chamado.
- `BatteryTray.exe --test-voice` fala a sequência de avisos (20, 15, 10 e 5%) para você conferir a voz.
- `BatteryTray.exe --snap <pasta>` salva um PNG do painel em cada tema, com dados de exemplo.
- O histórico dos últimos 14 dias fica em `%APPDATA%\BatteryTray\historico.txt`.
- Cada aviso fica registrado em `%APPDATA%\BatteryTray\avisos-log.txt`: a faixa, a leitura e se o áudio tocou.
- A configuração fica em `%APPDATA%\BatteryTray\config.txt`.

## Voz dos avisos
O BatteryTray toca os áudios da pasta `vozes`, ao lado do `.exe`. Eles são gravados uma vez com uma voz neural gratuita, por padrão a **Francisca**, a mesma da leitura em voz alta do Edge. Se a pasta não existir, ele fala com a voz do próprio Windows (Microsoft Maria), que soa mais robótica.

Para gerar os áudios, uma vez só (precisa de internet nesse momento):

```powershell
python -m pip install --user edge-tts
powershell -ExecutionPolicy Bypass -File gerar-vozes.ps1
```

O script só grava os áudios que ainda não existem. Para outra voz, use `-Voz pt-BR-ThalitaMultilingualNeural` (feminina) ou `-Voz pt-BR-AntonioNeural` (masculina), junto com `-Refazer`. Os áudios não ficam no repositório: cada um gera os seus. Quem já tinha gerado antes da versão 1.1 pode rodar o script de novo: ele grava só os áudios novos (21 a 30% e "carga completa").

## O que o programa faz no seu PC
- Abre os receptores HID listados acima e manda os comandos de leitura de bateria. Nenhum comando grava nada no dispositivo.
- Para o teclado, só consulta a propriedade de bateria que o Windows já mantém para o dispositivo Bluetooth.
- Com AirPods conectados, escuta os anúncios Bluetooth LE por perto e usa só os do modelo conectado. Não envia nada e não grava os anúncios.
- Grava `%APPDATA%\BatteryTray\config.txt`, o `historico.txt`, o `avisos-log.txt` e, só com a escuta passiva ligada, o `teclado-log.txt`.
- Grava `HKCU\Software\Microsoft\Windows\CurrentVersion\Run\BatteryTray`, mas só quando você marca "Iniciar com o Windows". Desmarcar apaga.
- Não acessa a internet. Só o `gerar-vozes.ps1`, que você roda à parte, usa a internet para gravar os áudios.
- Em telas com zoom (125%, 150%…), o painel se ajusta sozinho para não sair borrado.

## Alerta de antivírus (falso positivo)
Alguns antivírus de heurística ou *machine learning* (por exemplo Bkav, Elastic e SecureAge no VirusTotal) podem marcar o `.exe`. Os motivos são:
- é pequeno, novo e sem assinatura digital, então não tem reputação;
- fala direto com dispositivos USB;
- fica escondido na bandeja;
- pode se registrar para iniciar com o Windows.

Nada disso é malicioso, e o código está todo aqui para conferir. Se preferir, compile você mesmo com o `build.ps1`.

## Limitações
- O mouse informa a bateria em passos de 10%.
- Os AirPods também informam em passos de 10%, e precisam do Windows 10 ou 11.
- O controle PS4 informa a bateria em 8 passos (12,5%) fora do cabo e em passos de 10% carregando.
- Mouse dormindo ou headset desligado aparece como "—", com o motivo, em vez de 0%.
- Se as leituras falharem, feche o iCUE ou o software da Redragon: eles usam o mesmo canal.

## Créditos
A interface (ícones na bandeja e painel) foi inspirada no [Wireless-Device-Battery-Monitor](https://github.com/ZGMFX01A/Wireless-Device-Battery-Monitor). Nenhum código foi copiado de lá: os protocolos foram lidos dos próprios dispositivos.

## Licença
[MIT](LICENSE)
