# WinFlow

Una barra de tareas moderna y ultra ligera (~25 MB RAM) para **Windows 11**, escrita en **C# / WPF (.NET 10)** sin dependencias NuGet externas. Combina el estilo **Windows 11 Fluent** con la fluidez de un **Dock flotante** y una **Barra Superior modular**.

## Características principales

- **Dock flotante estilo Windows 11 Fluent**
  - Efecto lupa suave (60fps bajo demanda, `0%` CPU en reposo) con redondeo personalizable (`4–22 px`).
  - **Botón de Inicio de Windows 11** (clic izquierdo abre Inicio, clic derecho abre el menú completo **Win+X**).
  - **Cajón de Aplicaciones integrado** (apps clásicas + Microsoft Store/MSIX) con buscador y botón **📌** para anclar/quitar del Dock en 1 clic.
  - **Múltiples Escritorios virtuales**: tarjetas 16:9 con vista previa visual, cambio con rueda del mouse y botón `+ Nuevo escritorio`.
  - **Vista previa de múltiples ventanas**: puntitos indicadores debajo del ícono y selector flotante con capturas reales.
  - **Arrastrar y soltar** para reordenar apps ancladas o anclar archivos `.exe` / `.lnk`, más sincronización en tiempo real con *"Anclar a la barra de tareas"* del Menú Inicio.
  - Menú contextual completo con **Finalizar tarea** y **Papelera interactiva**.
- **Panel de Estado Inferior Derecho** (activable/desactivable)
  - A juego con el Dock (evita solapamientos desplazando el Dock automáticamente hacia la izquierda).
  - Botón **`^` de apps en segundo plano**, **Spotlight**, **Wi-Fi**, **Bluetooth**, **Sonido**, **Batería**, **Centro de Control**, **Reloj/Fecha en 2 líneas** y **Notificaciones**.
- **Barra Superior Fluent de 3 islas flotantes** (activable/desactivable)
  - Isla izquierda (menú Windows, ícono y nombre de app activa, menús rápidos), isla central (fecha/hora), isla derecha (Spotlight, escritorio virtual activo, red, Bluetooth, audio, batería y Centro de Control).
- **Popups interactivos nativos**
  - **Wi-Fi / Red**: lista redes cercanas, muestra señal e IP, conecta/desconecta directamente.
  - **Bluetooth**: interruptor ON/OFF, lista de dispositivos emparejados/conectados y conexión en 1 clic.
  - **Sonido**: slider de volumen, silencio y **selector de dispositivos de salida de audio** en vivo (CoreAudio / `IPolicyConfig`).
  - **Batería y Energía**: porcentaje, tiempo restante y cambio de **Plan de energía** en 1 clic.
  - **Centro de Control**: cambio instantáneo entre **Modo Oscuro / Modo Claro**, control de barra superior/inferior, barra de Windows, efecto lupa, auto-ocultado, volumen y brillo.
  - **Spotlight (`Alt + Espacio`)**: búsqueda de apps, calculadora rápida y comandos.
- **Soporte Multi-Monitor (Pantallas Extendidas)**
  - Barra Superior y Dock independientes en todos los monitores conectados (incluidos monitores verticales y configuraciones con **DPI mixto**, ej. 175% + 100%).
  - **Botón de Inicio nativo en pantallas secundarias**: abre el Menú Inicio de Windows 11 directamente en el monitor donde haces clic mediante UI Automation.
  - **Reserva automática de área de trabajo** por monitor (`SHAppBarMessage` en el principal + `SPI_SETWORKAREA` silencioso en secundarios) para que las ventanas maximizadas nunca queden debajo de la barra superior ni del Dock.
  - Detección en caliente al conectar o desconectar pantallas (`DisplaySettingsChanged`) e interruptor en vivo desde el Centro de Control y Configuración.
- **Protección de barra de Windows / Windhawk**
  - Oculta la barra nativa al iniciar y la restaura siempre al cerrar (incluye atajo global **`Ctrl + Alt + T`** y el script de respaldo `RestaurarBarraWindows.ps1`).

## Atajos globales

| Atajo | Acción |
|---|---|
| `Ctrl + Alt + T` | Mostrar / ocultar la barra de tareas original de Windows |
| `Alt + Espacio` | Abrir / cerrar Spotlight |

## Requisitos y compilación

- **Windows 11** (64-bit)
- **.NET 10 SDK**

```powershell
dotnet build MacBar.csproj -c Release
.\bin\Release\net10.0-windows\WinFlow.exe
```

### Instalación permanente e inicio automático con Windows

Para instalar **WinFlow** en `%LOCALAPPDATA%\WinFlow`, registrar su inicio automático al prender/reiniciar Windows y crear su acceso directo en el Menú Inicio:

```powershell
powershell -ExecutionPolicy Bypass -File .\InstalarWinFlow.ps1
```

## Autor

Desarrollado por **Deivi Junior Abreu Abreu** ([@daburabreu93](https://github.com/daburabreu93)).

- GitHub: [github.com/daburabreu93/WinFlow](https://github.com/daburabreu93/WinFlow)

## Licencia

MIT © Deivi Junior Abreu Abreu
