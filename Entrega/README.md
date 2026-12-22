# Urgencias

Servicio de urgencias ficticio en .NET 10. La API calcula la prioridad de atención, registra demoras y solicita boxes. Se puede reproducir un turno histórico sin base de datos o trabajar en vivo con PostgreSQL. El simulador de camas corre en un proceso independiente. `GET /health` comprueba que cada proceso responde.

## Estados y decisiones

Una llegada abre una visita. El triage inicia la espera, el inicio de atención con box la termina y el alta o la hospitalización cierran la visita. Un nuevo ingreso abre otro episodio. El [modelo de dominio](docs/dominio.md) detalla las transiciones.

- La cola ordena por categoría efectiva, hora de triage e identificador. C3, C4 y C5 suben una sola categoría al superar el doble del objetivo original. El motivo incluye la espera exacta.
- La solicitud de box pasa de `sin_asignar` a `solicitando` y después a `asignado` o `pendiente`. La espera continúa hasta el inicio de atención. Una respuesta tardía incompatible queda registrada para conciliación.
- El historial de eventos aceptados permite reconstruir la cola. Las decisiones rechazadas también se conservan para responder a duplicados. PostgreSQL serializa las decisiones y guarda los avisos antes de enviarlos por SignalR. Se libera la transacción antes de esperar al sistema de camas.

## Pruebas y defensa

Desde Entrega, ejecutar `dotnet test tests/Urgencias.AcceptanceTests` para CA1–CA6, la cola de mediodía y las alertas históricas. Para incluir la integración con PostgreSQL en la suite completa, configurar la base descartable indicada más abajo. Sin esa variable, las pruebas que requieren PostgreSQL se omiten.

**Si camas cae dos horas**, la API sigue recibiendo triage, recalculando prioridades y alertando. La solicitud pendiente conserva la misma clave al reintentar y después de reiniciar. La [guía de defensa](docs/verificacion.md) explica cómo comprobarlo y qué límites tiene la demostración.

## Uso de IA

Se utilizó Codex para analizar el enunciado y los datos ficticios, implementar la API, el simulador y las pruebas, y preparar la documentación. La revisión asistida detectó, entre otros problemas, una respuesta tardía que podía sobrescribir el box real. Se reprodujo con pruebas de éxito y falla y se corrigió recargando el estado dentro de la transacción. La evidencia de aceptación se compara con los archivos originales de Requerimiento.

## Ejecución local

Desde esta carpeta con el SDK de .NET 10 instalado, ejecutar los dos últimos comandos en terminales separadas.

```powershell
dotnet build Urgencias.slnx
dotnet test Urgencias.slnx
dotnet run --project src/Urgencias.Api
dotnet run --project src/Urgencias.CamasSimulator
```

Consultar [API](http://localhost:5080/health) y [simulador](http://localhost:5081/health). Las pruebas de integración arrancan ambos servicios en memoria.

## Reproducir el mediodía desde Entrega

```powershell
$eventos = Get-Content ../Requerimiento/eventos.jsonl | ForEach-Object { ConvertFrom-Json $_ }
$body = @{ corte = '2026-12-16T12:00'; eventos = $eventos } | ConvertTo-Json -Depth 5
$api = 'http://localhost:5080/api/v1'
Invoke-RestMethod -Method Post -Uri "$api/replay" -ContentType application/json -Body $body
Invoke-RestMethod -Method Post -Uri "$api/simulations/assign-next" -ContentType application/json -Body $body
Invoke-RestMethod http://localhost:5081/estado
```

Usar fechas locales sin zona, como en el archivo original. Ambas rutas admiten hasta 10.000 eventos por solicitud, incluidos los posteriores al corte. Si se supera el límite, responden HTTP 413. Cada petición reconstruye una cola independiente. Para un mismo instante se procesan llegada, triage, inicio de atención y cierre, en ese orden. En una misma fase se desempata por `event_id` ordinal.

La primera llamada no modifica el simulador. Devuelve cola, identificadores rechazados, duplicados y alertas de saturación. Se espera una cola de 25 pacientes al mediodía. El motivo de escalamiento usa minutos para duraciones enteras y el formato `[d.]hh:mm:ss[.fffffff]` para fracciones de minuto.

Por defecto, la reproducción evalúa la saturación hasta el corte, incluso entre eventos. Revisa cada escalamiento y repite la alerta a los 60 minutos si aún esperan cinco o más C3. Los horarios se muestran con precisión de minutos. Para comparar con las 11 alertas del archivo histórico, incluir `"solo_eventos": true` en el JSON. Ese modo evalúa la saturación únicamente después de eventos aceptados.

La segunda llamada intenta asignar al primero de esa cola y devuelve la cola con su estado, box, intentos y alerta si corresponde. Si está vacía responde 204. No avanza al siguiente por sí sola. La clave combina paciente y hora de triage. Docker Compose guarda las reservas en el volumen `reservas`. Para ejecución local, definir `Simulation__StoragePath` con la ruta de un archivo JSON privado antes de iniciar el simulador. Sin esa variable usa memoria. Su modo predeterminado simula latencia y errores 503. Para pruebas, definir `Simulation__Mode` como `success`, `recover` (dos fallas iniciales) o `unavailable`.

Si se pierde la respuesta de una reserva o llega un JSON incompleto, el cliente vuelve a solicitar el box con la misma clave, hasta tres intentos en total.

## Docker Compose

El [flujo de GitHub Actions](../.github/workflows/urgencias.yml) ejecuta las pruebas con PostgreSQL descartable y publica los resultados TRX en cada PR hacia main, al actualizar main o al iniciarlo manualmente. También reconstruye ambas imágenes sin caché, consulta la cola autenticada y comprueba que la reserva sobreviva a la recreación del simulador. Para esta comprobación usa `SIMULATION_MODE=success`. El modo predeterminado de Compose conserva la latencia y los errores aleatorios.

Ejecutar `docker compose up --build` para iniciar la API y el simulador sin PostgreSQL ni archivo de entorno. Usar los mismos enlaces de salud. Para detenerlos, ejecutar `docker compose down`.

### PostgreSQL

Desde Entrega, copiar .env.example a .env y definir POSTGRES_PASSWORD y JOURNAL_API_KEY.
Usar una clave aleatoria de 32 bytes en hexadecimal, independiente de la contraseña de PostgreSQL.
Enviar la clave en la cabecera `X-API-Key` para events, queue y alerts. Una clave ausente o incorrecta
devuelve 401. La clave compartida permite lectura y escritura. Usar HTTPS fuera de localhost.
La ruta /health y las simulaciones permanecen públicas. Ejecutar
`docker compose -f docker-compose.yml -f compose.database.yml --profile database up --build`.
Para detener el conjunto, usar el mismo comando con `down` en lugar de `up --build`. El volumen conserva los datos.
Fuera de Docker, definir JournalApiKey y ConnectionStrings__Urgencias con una conexión Npgsql a una base dedicada vacía.
Esta conexión tiene prioridad sobre JournalPassword. Con persistencia habilitada, la API exige la clave al arrancar.
EF Core crea el esquema inicial con EnsureCreated. No actualiza esquemas existentes.

- POST /api/v1/events recibe un evento según docs/contratos.md. Enviar en orden cronológico local sin zona. A igual hora se respeta el orden de recepción. Las transiciones inválidas y eventos anteriores al corte quedan registrados con 422. Repetir un identificador válido devuelve 200 con la decisión original.
- GET /api/v1/queue muestra la espera y prioridad a la hora de Santiago o al último evento aceptado si es posterior. El corte inicial es nulo.
- GET /api/v1/alerts devuelve alertas de demora, escalamiento y saturación en orden descendente. El filtro since es inclusivo y usa hora local sin zona.

La versión identifica la última decisión registrada, incluidos rechazos. Para identificar una vista se debe considerar también el corte, que cambia con el reloj. Las simulaciones no escriben datos.

Con PostgreSQL activo, una instancia de la API actualiza la cola al recibir eventos, en cada consulta y cada segundo aunque no haya tráfico. Cada minuto vuelve a leer el historial. Las esperas usan horas locales sin desfase. Para pruebas históricas con corte fijo se debe utilizar /api/v1/replay.

La demora aparece al superar el objetivo y el escalamiento al superar el doble para C3 a C5. El inicio de atención cancela los avisos pendientes. Si persisten cinco C3 efectivos se repite la alerta de saturación cada hora. Los avisos del reloj se calculan en memoria y se reconstruyen al reiniciar desde los eventos de PostgreSQL. Un evento tardío aceptado puede corregir la vista. No se envían notificaciones externas. El recorrido completo del historial en escrituras y recargas limita esta versión a volúmenes pequeños.

Para probar el reinicio, definir URGENCIAS_TEST_DB con una conexión a un servidor PostgreSQL descartable con permiso de crear bases y ejecutar `dotnet test Urgencias.slnx`. La prueba crea una base test_ con sufijo aleatorio por ejecución. Descartar el contenedor de pruebas al finalizar.

### Asignación persistente y recuperación

Con el perfil de base activo, la API crea las tablas adicionales al arrancar. El usuario de PostgreSQL necesita permisos para crear tablas e índices. Todas las rutas siguientes requieren la cabecera `X-API-Key`.

1. Consultar `GET /api/v1/queue/next`. Devuelve `version` y `paciente`, o 204 si nadie requiere una reserva.
2. Enviar a `POST /api/v1/box-assignments` un cuerpo como `{"paciente_id":"PAC-104","version":42}`. Usar la versión observada. Un 409 requiere volver a consultar. Un 202 confirma que se guardó la solicitud, todavía sin garantía de box.
3. Consultar `GET /api/v1/queue` para ver `estado_box` y, una vez asignado, `box`. La reserva no retira al paciente. El evento `inicio_atencion` debe indicar el box confirmado.

El proceso elige solicitudes elegibles por prioridad y usa el identificador de solicitud como clave estable. Cada ciclo tiene hasta tres intentos de tres segundos. Tras una falla se registra una alerta `pendiente_box` y el siguiente ciclo queda habilitado a los 30 segundos. Tras una interrupción durante la llamada, la solicitud vuelve a estar disponible al vencer su reserva de procesamiento de un minuto. Un inicio de atención cancela los ciclos pendientes. Si la respuesta tardía indica otro box se registra para conciliación. El simulador admite una instancia por archivo. Confirma la escritura mediante reemplazo del archivo antes de responder. Conservar el volumen de reservas junto al de PostgreSQL entre reinicios.

### Circuito de camas

Tras tres intentos fallidos en un ciclo, el proceso de reservas persistentes suspende las llamadas durante 30 segundos. Las nuevas solicitudes quedan pendientes con alerta sin sumar intentos HTTP. Al vencer el plazo, el proceso prueba un ciclo con la primera solicitud elegible por prioridad. Si agota los intentos vuelve a abrir el circuito. El circuito reside en memoria y se reinicia al arrancar la API. Las solicitudes y sus claves permanecen en PostgreSQL.

### Notificaciones y métricas

Conectar a `/hubs/urgencias` con la misma cabecera en negociación y transporte. Para navegadores usar Long Polling con cabeceras personalizadas. Los eventos son `QueueUpdated`, `BoxAssigned`, `BoxAssignmentFailed`, `PatientEscalated`, `WaitingTimeExceeded` y `SaturationDetected`. El cliente deduplica por `message_id` y consulta cola y alertas al conectar, reconectar o recibir un aviso. Los cambios del reloj pueden compartir versión.

PostgreSQL guarda los avisos de comandos en su transacción. Los avisos del reloj se reconstruyen desde el historial y se insertan antes de publicar la vista. El publicador recupera mensajes sin enviar al iniciar. Marcar un mensaje enviado confirma el envío al hub, no la recepción individual. Una interrupción entre envío y confirmación puede repetir el mensaje. Se admite una instancia de API.

`GET /api/v1/metrics` informa pendientes, demoras y escalamientos actuales, publicaciones pendientes y acumulados de ciclos completados (reintentos dentro del ciclo, errores totales, errores 503, timeouts y conciliaciones). Las llamadas interrumpidas antes de registrar el ciclo no se contabilizan.
