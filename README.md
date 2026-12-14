# A11y Capture 0.2

Aplicación portátil de Windows: selecciona una región de pantalla y envía el PNG original directamente a una carpeta existente de Google Drive. No necesita Drive para escritorio, proyectos, IDs de tickets ni edición de imágenes.

## Configuración OAuth (administrador, una vez)
1. Abre https://console.cloud.google.com/ y selecciona tu proyecto.
2. Habilita Google Drive API: https://console.cloud.google.com/apis/library/drive.googleapis.com
3. En Google Auth Platform configura Branding, Audience y Data Access. Si todos los usuarios pertenecen a la misma organización Google Workspace y se permite, elige Internal. En otro caso, configura External en Testing y añade las cuentas de prueba autorizadas.
4. En Data Access añade https://www.googleapis.com/auth/drive y los permisos OpenID/email. **Esta versión usa el permiso restringido drive** para permitir pegar enlaces de carpetas existentes arbitrarias. Aunque la aplicación solo consulta el destino y crea/verifica PNG, el permiso concedido es amplio. Para distribución externa en producción pueden aplicar requisitos de verificación de Google. En Testing externo, los refresh tokens de estos permisos suelen caducar en siete días. No distribuyas esta versión fuera del grupo autorizado hasta revisar el alcance. Una versión futura con Google Picker y drive.file permitiría limitar los permisos.
5. En Clients crea un OAuth client ID de tipo Desktop app (Aplicación de escritorio). Descarga el JSON de cliente instalado. No uses claves de cuenta de servicio ni API keys.
6. Entrega el archivo de cliente OAuth por un canal privado autorizado al equipo. No lo publiques ni lo subas a GitHub. Puedes ponerlo como credentials.json junto al EXE, o seleccionarlo con Configurar OAuth dentro de la aplicación. El programa guarda los datos OAuth y tokens cifrados con Windows DPAPI (usuario actual).

## Uso diario
- Abre A11yCapture.exe y selecciona Iniciar sesión con Google. Se abre el navegador del sistema; no se solicitan contraseñas en la aplicación.
- Pega el enlace HTTPS de una carpeta existente (drive.google.com/drive/folders/...) y pulsa Validar y guardar. Se comprueba que es una carpeta activa y que la cuenta puede añadir archivos. Compatible con unidades compartidas si las políticas y permisos lo permiten.
- Pulsa **Capturar región** o minimiza la app a la bandeja. Pulsa Ctrl+Alt+S desde cualquier aplicación y arrastra para seleccionar la región. Suelta para capturar. Esc cancela. También puedes usar Pantalla completa y el retraso opcional.
- Al guardar o cancelar, la aplicación permanece en segundo plano. Puedes hacer otra captura mientras se sube la anterior. Para volver al historial, haz doble clic en el icono junto al reloj. Con el botón derecho puedes capturar una región, capturar la pantalla completa o salir.
- Después de capturar, escribe el nombre y pulsa Enter para guardar. La extensión .png se añade automáticamente. Esc descarta la captura. Cada original tiene su propia carpeta local, aunque se repita el nombre. Se conserva localmente y se sube directamente a la carpeta validada mediante Google Drive API. El historial indica Subido a Drive únicamente tras comprobar ID, nombre, carpeta y checksum. Selecciona una fila y pulsa Ver en Drive.
- Cambia el enlace y vuelve a validarlo para trabajar en otra carpeta. Las capturas ya pendientes conservan su cuenta y destino originales. Los reintentos utilizan IDs pre-generados para evitar duplicados en caso de respuesta perdida.
- Si se pierde la conexión, reintenta mientras la app esté abierta o al abrirla de nuevo. Si caduca el acceso, desconecta e inicia sesión con la misma cuenta. Las capturas antiguas de la versión local 0.1 no se migran automáticamente.
- Desconectar elimina la sesión local; para revocar la autorización de Google, usa https://myaccount.google.com/connections.

## Descargar
En https://github.com/CyberKen10/screenshoot_a11y/actions abre una ejecución exitosa de Windows build correspondiente a esta versión y descarga A11yCapture-win-x64. Descomprime y ejecuta A11yCapture.exe. El paquete autocontenido no necesita .NET instalado, pero no está firmado. Verifica su procedencia y la política de seguridad de tu organización.

Alternativa de desarrollo con .NET 8 SDK:
```powershell
dotnet run --project A11yCapture.csproj
dotnet publish A11yCapture.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -o publish
```

## Skill de auditoría
La persona indica al agente qué PNG corresponde al issue u OO y le facilita acceso autorizado a la carpeta. El agente debe confirmar la correspondencia visual, preservar el original y guardar anotaciones separadas. Solo escribe en Sheet o Jira si está autorizado. No se modifica el repositorio de la Skill.

## Privacidad y pruebas
Capturas explícitas únicamente. No hay telemetría ni contraseñas. Las imágenes y la cola se almacenan en %LOCALAPPDATA%\\A11yCapture\\captures; aplica tu política de retención. Las capturas locales no están cifradas por la aplicación. No incluyas datos sensibles innecesarios. No hagas pública una carpeta para que el agente pueda leerla.

Antes de producción: prueba inicio de sesión, carpeta válida y carpeta sin permisos, captura y cancelación, atajo minimizado, cambio de carpeta, cambio de cuenta, desconexión de red y reintentos, ausencia de duplicados, PNG en Drive y monitores con distintas escalas DPI. La compilación CI no equivale a una prueba funcional del OAuth o de las capturas en Windows.
