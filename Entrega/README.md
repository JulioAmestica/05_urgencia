# Urgencias

Primera implementación por lotes en .NET 10. La API procesa eventos históricos y permite simular una asignación. Ambos servicios exponen `GET /health`. El resultado `Healthy` indica que el proceso responde. Ver el [diseño objetivo](docs/README.md).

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

La segunda llamada intenta asignar al primero de esa cola y devuelve la cola con su estado, box, intentos y alerta si corresponde. Si está vacía responde 204. No avanza al siguiente por sí sola. La clave combina paciente y hora de triage. El simulador conserva las asignaciones en memoria hasta reiniciar. Su modo predeterminado simula latencia y errores 503. Para pruebas, definir `Simulation__Mode` como `success`, `recover` (dos fallas iniciales) o `unavailable`.

Si se pierde la respuesta de una reserva o llega un JSON incompleto, el cliente vuelve a solicitar el box con la misma clave, hasta tres intentos en total. SignalR y el outbox siguen pendientes.

## Docker Compose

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
