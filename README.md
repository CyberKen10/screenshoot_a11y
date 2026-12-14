# A11y Capture

Aplicación Windows para capturar una región de pantalla y enviar PNG originales a una carpeta elegida por el usuario, sincronizada mediante Google Drive para escritorio.

## Flujo
1. Instala Google Drive para escritorio e inicia sesión con la cuenta autorizada.
2. Desde el Explorador comprueba que puedes acceder a la carpeta de evidencias en Google Drive (también puede ser una carpeta compartida con permiso de escritura).
3. Abre A11y Capture, selecciona esa carpeta en **Destino**. La app crea una subcarpeta `originals`.
4. Opcionalmente indica proyecto, referencia de issue y Main / OO. Usa Ctrl+Alt+S, arrastra una región y suelta. Esc cancela. La imagen se guarda sin anotaciones. 
5. El PNG y su JSON se guardan primero en una cola local y se copian al destino automáticamente. Si falla, se reintenta mientras la app esté abierta, y al volver a abrirla.
6. El estado «Copiado al destino» NO confirma la subida al servidor. Google Drive para escritorio realiza esa sincronización; verifica su estado o el navegador de Drive.

## Ejecutar
Descarga el artefacto A11yCapture-win-x64 en **Actions > Windows build**, cuando exista una ejecución exitosa. Descomprime y ejecuta A11yCapture.exe. No necesita instalar .NET si se usa el artefacto autocontenido. El binario no está firmado; comprueba su origen y las políticas de seguridad de tu organización antes de ejecutarlo.

Alternativa con .NET 8 SDK para Windows, desde la raíz:
```powershell
dotnet run --project A11yCapture.csproj
```
Publicar:
```powershell
dotnet publish A11yCapture.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

## Integración con la Skill
Da al agente acceso autorizado a la carpeta de Drive. Debe consultar `originals/*.json` y el PNG cuyo nombre indica `source_png`; comprobar proyecto, issue_ref y occurrence, y confirmar correspondencia visual. Si falta identificación o es ambigua, preguntar. Verificar SHA-256 cuando sea posible. No sobrescribir el original: generar la anotación en una carpeta separada `annotated` con el mismo capture_id. Preservar el defecto observado y no inventar marcas, datos, colores ni resultados. Guardar el enlace autorizado en el Sheet y adjuntar el archivo en Jira solo con permisos y autorización, siguiendo los workflows de la Skill. La app no edita Sheets, Jira ni el repositorio de la Skill.

## Privacidad
No se captura en segundo plano ni se envía nada al pulsar Esc. No hay telemetría ni credenciales en el código. Solo captura solicitada; revisa que la región no incluya información sensible. Los originales quedan en %LOCALAPPDATA%\\A11yCapture\\captures incluso tras copiarse: aplica la política de retención de tu organización. El destino de cada captura pendiente queda fijado en el momento de capturarla. El enlace a Drive por sí solo no basta: esta versión usa la carpeta sincronizada local, no la API de Google Drive. No cambies la visibilidad de la carpeta para permitir al agente leerla.
