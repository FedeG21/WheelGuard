# WheelGuard

Utilidad liviana para Windows (bandeja del sistema) en C# / .NET 11 que deshabilita **únicamente la colección HID de control de volumen** (*Consumer Control*) del auricular que elijas, evitando cambios accidentales si la ruedita está falseada sin afectar el audio, el micrófono ni las teclas multimedia del teclado.

## Características

- **Detección automática de auriculares USB / dongle**: lista todos los dispositivos HID con `HID_DEVICE_SYSTEM_CONSUMER` (`UP:000C_U:0001`) junto al nombre del producto.
- **Bloqueo selectivo desde la bandeja del sistema**: elegí uno o varios auriculares en **Dispositivos (ruedita/volumen)**; la selección se guarda en `%LocalAppData%\WheelGuard\config.json`.
- **Reconexión automática**: escucha `WM_DEVICECHANGE` (`DBT_DEVNODES_CHANGED`) para volver a bloquear la ruedita si desconectás o cambiás el dongle de puerto USB.
- **Inicio automático sin UAC**: crea una tarea programada en Windows (`WheelGuard`, `LogonTrigger`, `HighestAvailable`) para arrancar elevado al iniciar sesión sin mostrar carteles de UAC.

## Uso

1. Ejecutá `WheelGuard.exe` (la primera vez pedirá permisos de administrador vía UAC).
2. Hacé clic derecho en el ícono de la bandeja del sistema → **Dispositivos (ruedita/volumen)** y tildá tu auricular.
3. Listo: el volumen sigue funcionando desde Windows o el teclado, mientras la ruedita del auricular queda anulada.

## Compatibilidad por tipo de conexión

- **USB o dongle inalámbrico** (Logitech G733, HyperX, Corsair, etc.): compatible.
- **Bluetooth**: utiliza perfil AVRCP en lugar de esta colección HID USB (no cubierto por este método).
- **Jack 3.5 mm**: la ruedita suele ser un potenciómetro analógico físico en el cable y no envía eventos por software.

## Requisitos y compilación

- Windows 10 / 11
- [.NET 11 SDK](https://dotnet.microsoft.com/) (o compatible con `net11.0-windows`)

```powershell
dotnet build -c Release
```

El ejecutable queda en `bin\Release\net11.0-windows\WheelGuard.exe`.
