Imports System.Globalization
Imports FO4_Base_Library
Imports FO4_Base_Library.Canon.CanonInterpretacion

''' <summary>Modal editor for a SINGLE MSWP substitution (Original / Replacement / optional Color Remap),
''' opened from the Material Swap editor's substitutions grid (Add / Edit / double-click a row). Replaces the
''' OLD inline-editable GridSubs (combo Original cell + Replacement text cell + free-typed combo entry) so the
''' grid can be pure read-only — killing the reentrant crash the inline combo edits caused.
'''
''' The Original combo is pre-populated with THIS GENDER'S mesh NIF materials (Nifcontent_Class_Manolo.Materiales) exactly as the
''' old grid combo was; it stays a DropDown (editable) so a swap whose Original isn't referenced by the mesh
''' can still be authored (the old free-text fallback). Replacement is typed or picked via the library
''' <see cref="DictionaryFilePicker_Form"/> (Materials\ + {.bgsm,.bgem}). On OK a fresh
''' <see cref="Canon.SustitucionEditable"/> is produced (deep-copied out); the caller reads it on DialogResult.OK.</summary>
Public Class MswpSubEntryEditor_Form

    ''' <summary>The edited substitution, valid only after <c>DialogResult.OK</c>. Fresh — the caller owns it.</summary>
    Public ReadOnly Property ResultSub As Canon.SustitucionEditable
        Get
            Return _result
        End Get
    End Property
    Private _result As Canon.SustitucionEditable

    ''' <param name="meshMaterials">Material paths the gender mesh references — the Original combo items.</param>
    ''' <param name="sub">The substitution to edit. DEEP-COPIED in (never aliased); Nothing starts empty.</param>
    Public Sub New(meshMaterials As IEnumerable(Of String), sub_ As Canon.SustitucionEditable)
        InitializeComponent()

        If meshMaterials IsNot Nothing Then
            For Each p In meshMaterials
                If Not String.IsNullOrEmpty(p) AndAlso Not ComboOriginal.Items.Contains(p) Then ComboOriginal.Items.Add(p)
            Next
        End If

        Dim src = If(sub_, New Canon.SustitucionEditable())
        ' Show the current Original even when it isn't one of the mesh's materials (out-of-list authoring).
        Dim orig = If(src.MaterialOriginal, "")
        If orig.Length > 0 AndAlso Not ComboOriginal.Items.Contains(orig) Then ComboOriginal.Items.Add(orig)
        ComboOriginal.Text = orig
        TextBoxReplacement.Text = If(src.MaterialReemplazo, "")

        ' Color remap: a checkbox marks it present/absent; the 0–1 slider (4 decimals) holds the index.
        CheckRemap.Checked = src.TieneIndiceDeColor
        SliderRemap.Value = If(src.TieneIndiceDeColor, Math.Max(0.0, Math.Min(1.0, CDbl(src.IndiceDeColor))), 0.0)
        SliderRemap.Enabled = CheckRemap.Checked

        AddHandler CheckRemap.CheckedChanged, Sub()
                                                  SliderRemap.Enabled = CheckRemap.Checked
                                                  UpdateRemapGradientUi()
                                              End Sub
        AddHandler SliderRemap.ValueChanged, Sub() PicRemapGradient.Invalidate()   ' only the marker moves
        AddHandler TextBoxReplacement.TextChanged, Sub() UpdateRemapGradientUi()     ' palette source changed
        AddHandler ComboOriginal.TextChanged, Sub() UpdateRemapGradientUi()
        AddHandler PicRemapGradient.Paint, AddressOf OnRemapGradientPaint
        ' Al final y no en FormClosed: la ventana todavia se puede pintar entre el cierre y su fin.
        AddHandler Me.Disposed, Sub() _gradientBmp?.Dispose()
        AddHandler ButtonBrowseReplacement.Click, AddressOf OnBrowseReplacement
        AddHandler ButtonOk.Click, AddressOf OnOk
        UpdateRemapGradientUi()
    End Sub

    Private _gradientBmp As Bitmap
    Private _gradientSourcePath As String = Nothing

    ''' <summary>The material whose color-remap PALETTE the index maps into: the Replacement when set, else the
    ''' Original (SNAM is optional — a swap may only change the remap of the original material).</summary>
    Private Function RemapSourceMaterial() As String
        Dim repl = TextBoxReplacement.Text.Trim()
        Return If(repl.Length > 0, repl, ComboOriginal.Text.Trim())
    End Function

    ''' <summary>Show the source material's greyscale palette in the gradient box (ALWAYS — the palette is visible
    ''' whether or not the remap is enabled, so the user can preview it), reloading the bitmap when the source
    ''' material changes. The marker is redrawn in <see cref="OnRemapGradientPaint"/>.</summary>
    Private Sub UpdateRemapGradientUi()
        Dim src = RemapSourceMaterial()
        If Not String.Equals(src, _gradientSourcePath, StringComparison.OrdinalIgnoreCase) Then
            _gradientBmp?.Dispose()
            _gradientBmp = LoadGreyscaleBitmap(src)
            _gradientSourcePath = src
            PicRemapGradient.Image = _gradientBmp
        End If
        PicRemapGradient.Invalidate()
    End Sub

    ''' <summary>Load the material's greyscale-to-palette texture as a horizontal gradient bitmap (rotated so the
    ''' remap axis runs along the width, mirroring Wardrobe Manager). Nothing when the material has no palette
    ''' texture / can't be loaded — the box then shows "no palette".</summary>
    Private Shared Function LoadGreyscaleBitmap(matPath As String) As Bitmap
        Try
            If String.IsNullOrWhiteSpace(matPath) Then Return Nothing
            Dim mat = MaterialResolver.TryLoadMaterialFromDictionary(matPath, Nothing, Nothing, Nothing)
            If mat Is Nothing OrElse String.IsNullOrEmpty(mat.GreyscaleTexture) Then Return Nothing
            Dim bytes = FilesDictionary_class.GetBytes(FO4UnifiedMaterial_Class.CorrectTexturePath(mat.GreyscaleTexture))
            If bytes Is Nothing Then Return Nothing
            Dim bmp = DirectXDDSLoader.CreateBitmapFromDDS(bytes)
            If bmp Is Nothing Then Return Nothing
            bmp.RotateFlip(RotateFlipType.Rotate270FlipNone)
            Return bmp
        Catch
            Return Nothing
        End Try
    End Function

    ''' <summary>Draw the vertical marker line at the current remap index (0–1 → x across the gradient); when the
    ''' material has no palette texture, a small hint instead of a blank box.</summary>
    Private Sub OnRemapGradientPaint(sender As Object, e As PaintEventArgs)
        Dim w = PicRemapGradient.ClientSize.Width
        Dim h = PicRemapGradient.ClientSize.Height
        If _gradientBmp Is Nothing Then
            TextRenderer.DrawText(e.Graphics, "no palette", PicRemapGradient.Font, New Point(2, 2), Color.DimGray)
            Return
        End If
        Dim idx = Math.Max(0.0, Math.Min(1.0, SliderRemap.Value))
        Dim x = CInt(Math.Round(idx * (w - 1)))
        ' Marker at the index — red when the remap is enabled (present), gray when it's off (preview only).
        Using pen As New Pen(If(CheckRemap.Checked, Color.Red, Color.Gray), 2.0F)
            e.Graphics.DrawLine(pen, x, 0, x, h)
        End Using
    End Sub

    ''' <summary>Pick a Materials\ file (loose+BA2, ext-filtered) via the library tree picker into Replacement.
    ''' Opens positioned on the current Replacement; when there's none yet, on the ORIGINAL material's folder
    ''' (a swap usually replaces a material with one in the same directory).
    ''' <para>⛔⛔ EL VALOR SE GUARDA SIN EL PREFIJO <c>Materials\</c>, y eso ES un cambio de bytes —
    ''' hecho con orden expresa del usuario (22-sep). Antes esto dejaba en la caja la CLAVE COMPLETA del
    ''' picker y de ahí iba derecho al <c>SNAM</c> del record (<c>CanonInterpretacion:2907</c>). El
    ''' corpus dice que esa forma no existe. Medido dos veces y por caminos distintos, con el mismo
    ''' CERO: con el lector de la app (orden de carga real, último override gana) da <b>4.181 MSWP,
    ''' 9.758 <c>SNAM</c> no vacíos, 0 con prefijo</b>; un censo independiente en Python sobre los
    ''' plugins del <c>Data</c> dio <b>4.158 / 9.613 / 0</b>. Los denominadores difieren porque el
    ''' segundo resuelve el ganador por orden alfabético y no por el orden de carga — el CERO no
    ''' difiere. O sea que este editor escribía una forma que ningún record tiene.
    ''' <para>Testigo: <c>Tools\MswpPrefijoGate</c>, que remide la ley en cada corrida y después pasa
    ''' un valor CON prefijo por ESTE formulario y su botón OK.</para>
    ''' <para>⛔ EL «Original» NO ESTABA AFECTADO, y está medido: sus ítems salen de los
    ''' materiales del NIF (<c>Materiales</c>), y ésos vienen SIN prefijo — 0 de 409 rutas de material sobre 400
    ''' mallas de actor. Por eso el arreglo toca un solo campo y no los dos: el <c>BNAM</c> ya salía
    ''' bien (0 de 9.637 en el corpus, que es lo mismo que escribe el editor).</para>
    ''' <para>El recorte va en LOS DOS puntos a propósito: acá, para que la caja muestre desde el
    ''' principio lo que se va a guardar, y en <c>OnOk</c>, que es la única puerta por la que el valor
    ''' sale hacia el record — así un valor tipeado a mano con el prefijo, o uno que quedó guardado por
    ''' la versión anterior de este editor, también se normaliza.</para></summary>
    Private Sub OnBrowseReplacement(sender As Object, e As EventArgs)
        Dim semilla = TextBoxReplacement.Text.Trim()
        If semilla.Length = 0 Then
            ' Sin Replacement todavía → abrir en la carpeta del ORIGINAL (un swap suele reemplazar un
            ' material por otro del mismo directorio). `ElegirClave` se encarga de normalizarlo.
            semilla = ComboOriginal.Text.Trim()
        End If
        Dim sel = PickerDeAssets.ElegirClave(Me, semilla, FilesDictionary_class.MaterialsDictionary_Filter)
        If Not String.IsNullOrEmpty(sel) Then TextBoxReplacement.Text = sel.StripPrefix(MaterialsPrefix)
    End Sub

    ''' <summary>Build the result substitution. An entirely empty row (no Original AND no Replacement) is
    ''' rejected so the grid never gains a content-less row.</summary>
    Private Sub OnOk(sender As Object, e As EventArgs)
        Dim orig = ComboOriginal.Text.Trim()
        ' ⛔ LA PUERTA POR LA QUE EL VALOR SALE HACIA EL RECORD: acá se saca el prefijo `Materials\`, que
        ' el corpus no tiene en ninguno de sus 9.613 `SNAM`. Va acá y no sólo en el selector porque el
        ' campo también se puede tipear, y porque un valor que quedó guardado con prefijo por la versión
        ' anterior de este editor se normaliza al volver a pasar por acá. Ver el `OnBrowseReplacement`.
        Dim repl = TextBoxReplacement.Text.Trim().StripPrefix(MaterialsPrefix)
        If orig.Length = 0 AndAlso repl.Length = 0 Then
            MessageBox.Show(Me, "Enter an Original and/or Replacement material.", "Material Substitution",
                            MessageBoxButtons.OK, MessageBoxIcon.Information)
            DialogResult = DialogResult.None
            Return
        End If

        Dim built As New Canon.SustitucionEditable With {.MaterialOriginal = orig, .MaterialReemplazo = repl}
        If CheckRemap.Checked Then
            built.TieneIndiceDeColor = True
            built.IndiceDeColor = CSng(SliderRemap.Value)
        End If

        _result = built
        DialogResult = DialogResult.OK
        Close()
    End Sub

End Class
