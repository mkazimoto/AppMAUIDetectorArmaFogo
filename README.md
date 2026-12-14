# Vigia - detector local de armas

<img width="720" height="1600" alt="Screenshot_20261213_231535" src="https://github.com/user-attachments/assets/a1ee1124-c387-4783-b89a-6bf292b5d4a6" />

Aplicativo .NET MAUI que inicia a captura contínua ao abrir a tela do detector e executa a inferência no próprio dispositivo usando ONNX Runtime. O botão permite pausar e retomar a análise. O modelo padrão `tinylens/weapon-detector-small` e seus metadados são incluídos no app, então a análise padrão funciona offline desde a instalação. Modelos personalizados são baixados para o armazenamento privado do dispositivo. O aplicativo não envia as imagens para inferência.

## Modelo padrão e configuração

O modelo padrão é `tinylens/weapon-detector-small`, com `onnx/model_quantized.onnx` (quantizado, cerca de 7 MB). Ele detecta armas de fogo e facas; a tela apresenta apenas rótulos relacionados a armas de fogo. A licença informada pelo modelo é Apache-2.0.

Ao abrir a tela, a detecção contínua inicia automaticamente: uma nova captura da câmera frontal é analisada assim que termina a análise anterior, com uma pausa de 500 ms entre capturas. Se a câmera não responder, o aplicativo tenta novamente e, após três tempos esgotados consecutivos, informa a falha e permite reiniciar. Use **Pausar detecção** para interrompê-la ou **Iniciar detecção** para retomá-la. Ao sair da tela, o ciclo é cancelado. O aplicativo redimensiona cada captura para as dimensões da entrada ONNX e aplica o pré-processamento de `preprocessor_config.json`. Suporta saídas `scores`/`boxes` ou DETR `logits`/`pred_boxes`. A confiança mínima padrão é 20%; nas configurações, informe um percentual inteiro de 0 a 100 e salve para aplicá-lo às próximas análises. Valores menores podem aumentar falsos positivos; valores maiores podem deixar de detectar objetos.

Para usar outro modelo, informe seu repositório público e caminho do ONNX nas configurações. O arquivo deve expor `config.json` com `id2label`, `preprocessor_config.json` e entradas/saídas compatíveis. Não é necessário token de inferência; a conexão é usada apenas para baixar pesos e metadados, nunca as capturas.

Quando uma possível arma é detectada, o resultado mostra a confiança, o tipo informado pelo modelo e as coordenadas da caixa em pixels na captura analisada. A orientação EXIF e o espelhamento horizontal da câmera frontal são corrigidos antes da inferência, da marcação e do salvamento, para manter a foto e as coordenadas alinhadas. A área da câmera exibe essa captura com a caixa e o rótulo, identificada como última captura analisada; ela pode diferir da prévia ao vivo. Quando não há detecção, a área volta a mostrar a prévia. O modelo padrão informa apenas a classe genérica “arma de fogo”, sem distinguir pistolas, rifles ou espingardas.

Ao surgir uma detecção positiva, o aplicativo toca `Resources/Raw/alarm.wav` uma vez; não repete o som a cada quadro. O alarme pode tocar novamente se a detecção desaparecer e voltar depois que o som terminar.

## Histórico local

Cada captura com uma possível arma é salva no SQLite no armazenamento privado do aplicativo, incluindo data, rótulos, confiança, coordenadas e a foto anotada. Use **Ver histórico** para consultar as capturas, da mais recente para a mais antiga; a detecção pausa enquanto o histórico está aberto e retoma ao voltar. É possível excluir todo o histórico após confirmação. Registros existentes de versões anteriores não têm metadados de orientação e não são corrigidos automaticamente; limpe o histórico para removê-los. Não há exclusão automática: a detecção contínua pode produzir muitos registros e consumir espaço rapidamente. O aplicativo não envia essas imagens, mas elas podem ser incluídas nos backups configurados no dispositivo.

Como alternativa, exporte o modelo DETR `Dricz/gun-obj-detection` com o script incluído, publique `model.onnx` no seu repositório e selecione esse repositório no aplicativo:

```powershell
python -m pip install torch transformers onnx
python tools\export_detr_to_onnx.py Dricz/gun-obj-detection --output model.onnx
hf upload <organizacao>/<repositorio> model.onnx model.onnx
```

## Deploy no Android

Faça o deploy usando a configuração **Debug** e mantenha **Fast Deployment** habilitado nas propriedades de compilação do Android. No Visual Studio, selecione **Debug** na barra de configuração antes de iniciar o deploy no dispositivo.

## Limitações

O aplicativo seleciona a câmera frontal e analisa capturas consecutivas enquanto a tela está ativa; sair da tela interrompe a detecção. O resultado é apenas indicativo: modelos podem produzir falsos positivos ou deixar de detectar objetos. Não use a análise como única base para decisões de segurança ou emergência.
