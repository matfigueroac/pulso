using LumenPlayer;

static void Check(bool result, string test)
{
    if (!result) throw new InvalidOperationException(test);
    Console.WriteLine("OK " + test);
}

var queue = new PlaybackQueue<string>();
queue.Append(["A", "B", "C"]);

var a = queue.Begin("A");
Check(queue.AfterEnd() == "B", "Finalizar avanza al siguiente");
var b = queue.Begin("B");
Check(!queue.CanStart(a) && queue.CanStart(b), "Cambiar durante la carga invalida el inicio anterior");
a.OnPlaying(null, EventArgs.Empty);
a.OnError(null, EventArgs.Empty);
Check(!b.Played && !b.Failed, "Eventos tardíos del anterior no afectan al nuevo");

var resume = new ResumePosition();
resume.Restore(new PlaybackBookmark(36000, "off"), 0);
resume.Observe(0, 100);
Check(resume.Position == 36000 && resume.Bookmark(b, false, "off") is null,
    "Una carga interrumpida conserva el marcador previo");
b.OnPlaying(null, EventArgs.Empty);
resume.Observe(36200, 300);
resume.Seek(51000, 400);
resume.Observe(36200, 500);
Check(resume.Bookmark(b, false, "off") == new PlaybackBookmark(51000, "off"),
    "Al quitar mientras se completa un salto se conserva el destino");
Check(resume.Bookmark(b, true, "off") == new PlaybackBookmark(0, "off"),
    "Finalizar reinicia la posición y conserva los subtítulos");
b.OnError(null, EventArgs.Empty);
Check(resume.Bookmark(b, true, "off") is null && resume.Bookmark(b, false, "off") is null,
    "Un error de reproducción conserva el marcador guardado aunque VLC haya indicado inicio");

Check(!queue.Remove("A").RemovedCurrent && queue.Request == b, "Quitar otro video conserva la reproducción");
var removal = queue.Remove("B");
Check(removal.Replacement == "C" && queue.Request is null && !queue.CanStart(b),
    "Quitar el actual propone el vecino e invalida su carga");
queue.Append(["D"]);
queue.Begin("D");
Check(queue.AfterEnd() is null, "El último termina sin repetición");
queue.CycleRepeat();
Check(queue.AfterEnd() == "C" && queue.Relative(1) == "C", "Repetir cola vuelve al primero");
queue.CycleRepeat();
Check(queue.AfterEnd() == "D" && queue.Relative(-1) == "C", "Repetir actual permite navegación manual");
Check(queue.Remove("D").Replacement == "C", "Quitar el último activo propone el anterior");
queue.Begin("C");
Check(queue.Remove("C").Replacement is null && queue.Current is null && queue.Items.Count == 0,
    "Quitar el único archivo deja la cola vacía");
queue.Append(["A", "B"]);
var pending = queue.Begin("A");
queue.Stop();
Check(!queue.CanStart(pending) && queue.Remove("A").Replacement is null,
    "Detener durante la carga y quitar después no arranca otro video");

var folderA = Path.Combine("biblioteca", "uno");
var folderB = Path.Combine("biblioteca", "dos");
var media = new[]
{
    Path.Combine(folderA, "Viaje.mp4"),
    Path.Combine(folderB, "Viaje.mp4"),
    Path.Combine(folderB, "Viaje.mkv"),
    Path.Combine(folderB, "Viaje.2.mp4")
};
var pairing = new SubtitlePairing(media);
Check(pairing.FindOwner(Path.Combine(folderB, "VIAJE.es.srt")) == 1,
    "Los subtítulos con nombres iguales prefieren el video de su carpeta");
Check(pairing.FindOwner(Path.Combine(folderB, "Viaje.mkv.es.srt")) == 2,
    "El nombre con extensión distingue dos formatos del mismo video");
Check(pairing.FindOwner(Path.Combine(folderB, "Viaje.2.es.srt")) == 3,
    "El título más largo coincide con el episodio correcto");
Check(pairing.FindOwner(Path.Combine(folderB, "Diálogo.srt")) == 0,
    "Un subtítulo elegido con nombre distinto conserva la asociación manual al primer archivo");

Check(pairing.FindLocal(Path.Combine(folderA, "Viaje.2.es.srt")) == 0,
    "La carpeta tiene prioridad sobre un título más largo en otra carpeta");
Check(pairing.FindLocal(Path.Combine(folderA, "Extra.es.srt")) is null,
    "Un subtítulo automático sin coincidencia no se asigna al primer video");
Check(pairing.FindOwner(Path.Combine("otro", "Viaje.2.mp4.v8.en.srt")) == 3,
    "La búsqueda global conserva los sufijos múltiples y la extensión");

var ordered = new PlaybackQueue<string>();
var changes = 0;
((System.Collections.Specialized.INotifyCollectionChanged)ordered.Items).CollectionChanged += (_, _) => changes++;
ordered.Append(["A", "B", "C", "D"]);
Check(changes == 1 && ordered.Items.Count == 4, "Una carga por lote solo notifica una vez a la vista");
var playing = ordered.Begin("B");
playing.Started = true;
Check(ordered.Move(3, 2) && ordered.AfterEnd() == "D" && ordered.Request == playing,
    "Reordenar cambia el próximo archivo sin reiniciar el activo");
Check(ordered.Move(1, 3) && ordered.Current == "B" && ordered.Request == playing && ordered.AfterEnd() is null,
    "Mover el archivo activo al final conserva la sesión");
Check(!ordered.Move(0, -1) && !ordered.Move(3, 4) && !ordered.Move(-1, 1) && changes == 3,
    "Los movimientos fuera de rango no modifican la cola");
ordered.CycleRepeat();
Check(ordered.AfterEnd() == "A", "Repetir respeta el nuevo orden");

Check(ordered.PlayNext("A") && ordered.AfterEnd() == "A" && ordered.CurrentIndex == 2 && ordered.Request == playing,
    "Poner después un archivo anterior conserva el activo y su sesión");
Check(!ordered.PlayNext("A") && !ordered.PlayNext("B") && !ordered.PlayNext("Z"),
    "El siguiente, el activo y una entrada ausente no alteran la cola");
ordered.Begin("D");
Check(ordered.PlayNext("A") && ordered.AfterEnd() == "A", "Adelantar un archivo posterior lo deja inmediatamente después");
ordered.Remove("D");
Check(ordered.CurrentIndex == -1 && !ordered.PlayNext("A"), "Sin archivo activo no hay posición siguiente");
var large = new PlaybackQueue<object>();
large.Append(Enumerable.Range(0, 10000).Select(_ => new object()).ToArray());
large.Begin(large.Items[0]);
while (large.AfterEnd() is { } next) large.Begin(next);
Check(large.CurrentIndex == 9999, "Avance secuencial de 10.000 entradas");

var temp = Directory.CreateTempSubdirectory("Pulso-queue-");
try
{
    string At(string name) => Path.Combine(temp.FullName, name);
    foreach (var name in new[] { "Clip 10.MP4", "Clip 2.mkv", "Clip 2.es.srt", "Ajeno.srt", "Notas.txt", "Clip 10.MP4.en.srt" })
        File.WriteAllText(At(name), "");
    Directory.CreateDirectory(At("extra"));
    File.WriteAllText(At("extra/otro.mp3"), "");
    var folder = MediaImport.Read([temp.FullName, At("ausente")]);
    Check(folder.Unavailable == 1 && folder.Entries.Select(e => Path.GetFileName(e.Path)).SequenceEqual(["Clip 2.mkv", "Clip 10.MP4"]),
        "La carpeta ordena episodios, ignora documentos y subcarpetas y tolera rutas ausentes");
    Check(folder.Entries[0].Subtitles.SequenceEqual([At("Clip 2.es.srt")]) &&
        folder.Entries[1].Subtitles.SequenceEqual([At("Clip 10.MP4.en.srt")]) && !folder.Entries[0].ExplicitSubtitles,
        "Solo se adjuntan subtítulos de la carpeta con nombre correspondiente");
    var manual = MediaImport.Read([At("Clip 10.MP4"), At("Clip 2.mkv"), At("Ajeno.srt"), At("Ajeno.srt")]);
    Check(manual.Entries[0].Path == At("Clip 10.MP4") && manual.Entries[0].ExplicitSubtitles &&
        manual.Entries[0].Subtitles.SequenceEqual([At("Ajeno.srt")]), "La selección manual conserva el orden y evita subtítulos repetidos");
    Check(MediaImport.Read([At("Ajeno.srt")]).StandaloneSubtitles.SequenceEqual([At("Ajeno.srt")]),
        "Se puede adjuntar solo un subtítulo al archivo activo");
    Check(MediaImport.Read([At("Notas.txt")]).Entries.Count == 1, "Todos los archivos sigue aceptando extensiones explícitas");
    try
    {
        MediaImport.Read([temp.FullName], new CancellationToken(true));
        throw new InvalidOperationException("No se respetó la cancelación");
    }
    catch (OperationCanceledException) { Check(true, "Cerrar cancela la lectura de carpetas"); }
}
finally
{
    temp.Delete(recursive: true);
}
