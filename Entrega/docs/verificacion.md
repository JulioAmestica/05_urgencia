# Plan de verificación y defensa

Estos son resultados esperados. Aún no se han ejecutado pruebas del backend. Usar los [eventos ficticios](../../Requerimiento/eventos.jsonl), el [diccionario](../../Requerimiento/LEEME.txt) y los [resultados de referencia](../../Requerimiento/ejemplos_aceptacion.json) sin modificarlos.

## Criterios de aceptación

| Caso | Preparación | Evidencia esperada |
|---|---|---|
| CA1 · R3 | Solo PAC-101 a PAC-104 hasta las 11:05 del 16-12-2026 | Orden PAC-103, PAC-104, PAC-101, PAC-102. |
| CA2 · R2 y R4 | PAC-104 en C4 desde las 07:00 | A las 11:00 sigue C4. A las 11:05 aparece C3 con un registro y motivo `escalada de C4 a C3: espera 245 min > 2 x 120 min`. |
| CA3 · R1 | Repetir un evento con el mismo identificador | Estado, escalamientos, alertas y notificaciones iguales a una sola ejecución. |
| CA4 · R1 | Enviar alta antes del triage | Rechazo informado y registrado. La visita no avanza. |
| CA5 · R5 | Simular dos fallas y un éxito | Tres intentos con la misma clave. Una sola asignación en GET /estado. |
| CA6 · R6 | Agotar tres intentos sin respuesta | Paciente pendiente de box, visible en cola, con alerta y trazabilidad de intentos. |

## Reproducción del día

1. Procesar las 311 líneas con reloj controlado. En el corte de las 12:00 incluir eventos hasta esa hora. La referencia espera 161 entradas, 5 duplicados ignorados, 4 rechazos y 25 pacientes en espera. Comparar también el orden, las categorías efectivas y las marcas de escalamiento de toda la lista.
2. Verificar los rechazos EV-9001 (alta sin llegada), EV-9003 (inicio sin triage), EV-9004 (triage sin llegada) y EV-0111 (segunda llegada de PAC-241 tras EV-9002). Los tres eventos deliberadamente desordenados explican solo parte de los rechazos.
3. Para R7, recorrer el archivo completo, incluidos los registros posteriores a las 18:00. Comparar las 11 emisiones de referencia a las 07:14, 08:18, 10:06, 11:08, 12:08, 13:09, 14:10, 15:13, 16:13, 17:13 y 18:14.

El modo `solo_eventos` reproduce las 11 horas de referencia. En modo continuo, si persisten cinco C3 la siguiente alerta se emite al cumplirse 60 minutos aunque no haya llegado otro evento. Las pruebas de intervalos sin eventos verifican esta diferencia.

Los eventos históricos EV-0008 y EV-0015 informan BOX-2 para PAC-203 y PAC-205 sin cierre registrado entre ambos. No deducir ocupación histórica ni solicitar nuevos boxes durante la reproducción.

## Pruebas en Entrega/tests

| Proyecto | Comprobación |
|---|---|
| Urgencias.UnitTests | Reloj controlado, límites estrictos, C1 inmediato, escalamiento único, C3 efectivo y saturación con 4 y 5 personas. |
| Urgencias.IntegrationTests | PostgreSQL real aislado, dos solicitudes simultáneas, respuesta tardía, reinicio con outbox pendiente y entrega por SignalR. |
| Urgencias.AcceptanceTests | CA1–CA6, corte del mediodía y alertas del día completo mediante las interfaces públicas. |

## Carga concurrente

Ejecutar `dotnet test tests/Urgencias.IntegrationTests --filter ConcurrentLoadKeepsOneBoxPerVisitAcrossRestarts` desde Entrega. La prueba envía 256 solicitudes concurrentes con 32 claves distintas, ocho solicitudes por visita. Comprueba que cada visita recibe un único box, que no se comparten boxes y que el simulador recupera las 32 relaciones al reiniciar. Evalúa consistencia en un servidor de prueba local. No estima la capacidad de producción.

## Demostración de caída prolongada

Desde Entrega, con `URGENCIAS_TEST_DB` apuntando al servidor descartable, ejecutar
`dotnet test tests/Urgencias.IntegrationTests --filter AssignmentSurvivesOutageAndRestartsWithOneKey`.

1. A las 10:00, dos solicitudes compiten por un C2. Solo una se acepta. Tres respuestas 503 dejan al paciente pendiente y generan una alerta.
2. Avanzar el reloj dos horas y reabrir la API con camas aún caído. El C2 sigue esperando con 120 minutos y el objetivo excedido. Un nuevo C1 pasa primero para la próxima solicitud.
3. Recuperar camas y reiniciar la API. La reserva del C2 se recupera con la clave original, sin iniciar atención automáticamente.

El salto del reloj prueba recuperación tras dos horas de tiempo lógico. No reproduce cada ciclo intermedio ni mide dos horas de rendimiento. El conector de esta prueba usa respuestas HTTP controladas. Para comprobar una reserva real en Docker, comparar el box de la cola con `GET /estado` del simulador después de reiniciar la API.
