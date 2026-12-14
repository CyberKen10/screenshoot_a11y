# A11y Capture

Aplicación Windows para seleccionar cualquier región de pantalla y guardar automáticamente el PNG original en una carpeta de Google Drive. No pide datos de proyectos ni de tickets, y no edita imágenes.

## Configuración (una sola vez)
1. Instala [Google Drive para escritorio](https://www.google.com/drive/download/) e inicia sesión con tu cuenta autorizada.
2. En el Explorador de Windows, localiza la carpeta de Drive donde quieres recibir las capturas. Debes tener permiso de escritura.
3. Abre A11y Capture y pulsa **Elegir carpeta**. Selecciona esa carpeta local de Drive. La aplicación recuerda tu elección.

## Capturar
- Pulsa **Ctrl + Alt + S** desde cualquier aplicación mientras A11y Capture esté abierto (puedes minimizarlo a la bandeja).
- Arrastra para elegir la región exacta; suelta para guardar. Esc cancela.
- Alternativamente, usa los botones Capturar región o Pantalla completa. El retraso opcional permite abrir menús o mostrar estados.
- El archivo PNG recibe un nombre único con fecha y hora UTC. Se guarda en una cola local y se copia automáticamente a la carpeta seleccionada. No hay pasos adicionales ni formularios.
- Si la copia falla, se reintenta periódicamente y al volver a abrir la app. El destino de cada captura pendiente queda fijado al capturarla.
- El historial indica **Copiado al destino**, no una confirmación de subida al servidor. Google Drive para escritorio realiza la sincronización; verifica su estado o consulta la carpeta desde Drive web.

## Descarga y ejecución
En [Actions](https://github.com/CyberKen10/screenshoot_a11y/actions), abre una ejecución exitosa de Windows build y descarga el artefacto A11yCapture-win-x64. Descomprime y ejecuta A11yCapture.exe. Es portátil y autocontenido: no requiere instalar .NET. No está firmado; verifica su origen y la política de seguridad de tu organización.

Alternativa: instala .NET 8 SDK en Windows, descarga el código y ejecuta desde la raíz:

```powershell
dotnet run --project A11yCapture.csproj
```

Para compilar un ejecutable:

```powershell
dotnet publish A11yCapture.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

## Skill de auditoría
El auditor proporciona al agente acceso autorizado a la carpeta de Drive y le indica qué PNG corresponde al issue u OO. La aplicación no hace esa asociación. El agente debe verificar la correspondencia visual, preguntar si es ambigua, conservar intacto el original y guardar las versiones anotadas por separado. Solo escribe en Sheet o Jira si está autorizado y sigue los workflows de la Skill. No se han modificado las instrucciones de la Skill.

## Privacidad y alcance
Solo se captura mediante una acción explícita, nunca de forma periódica. Esc cancela. Revisa que la región no incluya información sensible. No hay telemetría ni credenciales en el código. Los originales y la cola permanecen en %LOCALAPPDATA%\\A11yCapture\\captures; aplica la política de retención de tu organización. El portapapeles es opcional. Esta primera versión utiliza Drive para escritorio, no OAuth ni la API de Drive: pegar un enlace web no basta. No hagas pública la carpeta para que el agente la lea.

## Prueba manual en Windows
1. Selecciona una carpeta de prueba y captura un rectángulo pequeño; comprueba dimensiones y colores del PNG.
2. Cancela con Esc; comprueba que no se crea ningún archivo.
3. Minimiza y prueba el atajo global.
4. Prueba un destino no disponible, restáuralo y comprueba el reintento.
5. Comprueba que el PNG aparece en Drive web.
6. Verifica selección en monitores con diferente escala DPI y que las capturas no incluyen el recuadro de selección.
