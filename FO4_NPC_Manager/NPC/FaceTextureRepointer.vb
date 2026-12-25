Imports FO4_Base_Library
Imports NiflySharp
Imports NiflySharp.Blocks

''' <summary>
''' Reapunta los slots de textura de la CARA de un shape exportado a la salida del bake de FaceGen.
''' No compone ni escribe ninguna textura: sólo reescribe paths dentro del <c>BSShaderTextureSet</c>.
'''
''' <para>LOS PATHS SON LOS DEL BAKE, no inventados. Cada uno está copiado del sitio que los
''' escribe, para que el NIF exportado apunte exactamente adonde el bake deja (o dejará) el archivo:</para>
''' <list type="bullet">
''' <item>FO4 — <c>FaceGenBuilder</c> slotPlan + canonicalNifPath: slots <b>0/1/7</b> (no 0/1/2) a
''' <c>Data\Textures\Actors\Character\FaceCustomization\&lt;plugin&gt;\&lt;id&gt;{_d,_msn,_s}.dds</c>,
''' CON el prefijo <c>Data\</c>. En FO4 el tint va horneado DENTRO del <c>_d</c>: no hay slot de
''' facetint ni pliegue que elegir.</item>
''' <item>SSE camino del motor — <c>FaceGenBuilder</c> tintDir: slot <b>6</b> a
''' <c>data\Textures\Actors\Character\FaceGenData\FaceTint\&lt;plugin&gt;\&lt;id&gt;.dds</c>.</item>
''' <item>SSE camino PLEGADO — <c>WriteSseFaceDiffuseWithOverlays</c>: slot <b>0</b> a
''' <c>FaceDiffuse\…</c> y slot <b>1</b> a <c>FaceNormal\…</c>, ambos SIN prefijo.</item>
''' </list>
'''
''' <para>EL PREFIJO NO ES COSMÉTICO. En SSE el slot 6 es el ÚNICO que lleva <c>data\Textures\</c>
''' porque lo carga otro loader del motor; los demás van relativos a <c>Data\Textures\</c>. Un path
''' mal prefijado deja el slot en NULL y la cara sale MARRÓN (ley medida, 40-bake-leyes-sse.md).</para>
'''
''' <para>EL SLOT 6 SE ESCRIBE EN LOS DOS CAMINOS DE SSE. El bake pliega el diffuse pero deja
''' "slots 3/6 = REALES, cadena pre-compensada": el motor puede reinstalar el slot 3 desde el TXST al
''' attachear la cabeza, y del slot 6 deriva algo más que el albedo (subsurface), que no se puede
''' plegar en una textura de diffuse. Por eso el pliegue AGREGA slots, no los neutraliza.</para>
''' </summary>
Public NotInheritable Class FaceTextureRepointer

    Private Sub New()
    End Sub

    ' (Los slots FO4 del bake de cara ya NO viven acá: son la columna Slot de FaceGenPaths.SalidasFo4, la
    '  misma tabla que recorren el bake y el packer. Tenerlos también como constantes propias era una cuarta
    '  copia del mismo dato, y el specular —que es el 7, no el 2— es justo el que invita a equivocarse.)
    ' Slots SSE.
    Private Const SseSlotDiffuse As Integer = 0
    Private Const SseSlotNormal As Integer = 1
    Private Const SseSlotFaceTint As Integer = 6

    ''' <summary>Qué le falta a la cara en el Data (<see cref="RepointOutcome.SinHornear"/>).</summary>
    Public Enum CaraSinHorneado
        Hecha = 0
        ''' <summary>Ninguna textura horneada: la cara lleva las del juego, sin los tintes del NPC.</summary>
        Nada = 1
        ''' <summary>Skyrim SE: el facetint está y los overlays plegados no.</summary>
        SinOverlays = 2
    End Enum

    ''' <summary>Qué se reescribió en un shape, para el resumen de la UI.</summary>
    Public Structure RepointOutcome
        ''' <summary>True si el shape era de cara y se le tocó al menos un slot.</summary>
        Public Repointed As Boolean
        ''' <summary>La forma es de cara y su horneado no está instalado: quedó con las texturas del juego que resolvió la vista (decisión del usuario del
        ''' 22-dic), o sólo con el facetint, sin los overlays plegados que nadie horneó.</summary>
        Public SinHornear As CaraSinHorneado
    End Structure

    ''' <summary>
    ''' Reapunta la cara de <paramref name="shape"/> si corresponde. Devuelve qué pasó.
    ''' <para>EL GATE ES EL SHADER TYPE, NO EL HEAD PART. El CK sólo redirige los slots cuando el
    ''' material del shape es <c>FaceTint</c> (RE CK 0x140edea00 / CK SSE 0x141d5c1a0), y esto NO equivale a
    ''' <c>HDPT.PartType=Face</c>: hay 8 NPCs vanilla medidos (MaleHeadManekin y compañía) con
    ''' PartType=Face cuyo shape está autorado con shader type Default, y ahí el CK deja los slots
    ''' como están. Gatear por PartType nos desviaría del CK justo en esos.</para></summary>
    Public Shared Function Repoint(nif As Nifcontent_Class_Manolo, shape As INiShape,
                                   plan As FaceTexturePlan, foldOverlays As Boolean,
                                   Optional resolvedMaterial As FO4UnifiedMaterial_Class = Nothing) As RepointOutcome
        Dim outcome As New RepointOutcome With {.Repointed = False}
        If nif Is Nothing OrElse shape Is Nothing Then Return outcome

        Dim bsls = TryCast(nif.GetShader(shape), BSLightingShaderProperty)
        If bsls Is Nothing Then Return outcome
        ' La clase que el CK ve es la del material colgado en el property: con archivo, la del factory (CK ApplyMaterialData
        ' 0x142BCC550 -> 0x142BC6F00); el campo crudo solo eligio la clase que LoadBinary construyo y se descarto (CK 0x142BD934E ->
        ' 0x142CBA850, el valor no se guarda en otro lado). Tools\re-docs\RE_FO4_SHADER_TYPE_CK_SAVE_2026-10-19 §1.2, §2.1.
        ' Sin material resuelto no hay otra fuente que el bloque.
        Dim esCara = If(resolvedMaterial IsNot Nothing, resolvedMaterial.IsEngineFace(),
                        bsls.ShaderType_SK_FO4 = NiflySharp.Enums.BSLightingShaderType.FaceTint)
        If Not esCara Then Return outcome

        Dim isSse As Boolean = (Config_App.Current IsNot Nothing AndAlso
                                Config_App.Current.Game = Config_App.Game_Enum.Skyrim)

        ' FO4: CORTAR EL LINK AL BGSM, o el repunte de abajo NO SE LEE NUNCA. Verificado en Fallout4.exe:
        ' con `prop+0x10` no vacío el motor carga el material y ApplyMaterialToGeometry (0x1421715E0)
        ' reemplaza el TEXTURE SET ENTERO (prop+0x1d0 ← mat+0x78, 0x14216B5A0); con el nombre vacío los 3
        ' call-sites de carga propia bailan en la guarda de largo (0x14167C620) y el shader inline manda.
        ' Se llama al MISMO método que usa el bake — no una copia. Copiarlo se probó y se desincronizó al
        ' toque (faltaba el centinela de Emissive y apagaba el Emissive en las 9 cabezas de FO4).
        '
        ' SSE TAMBIÉN se transcribe (22-dic), como el bake: no hay nombre de material que cortar (0 de 4.025 shapes de head part lo traen), pero la vista
        '    dibuja las texturas que resolvió para el NPC (el juego de texturas de su cara: FTST / la raza), y el shader del NIF fuente trae las suyas.
        ' SIN material resuelto NO se corta el nombre: dejaría al shape con el shader inline del NIF
        '    fuente, que en las cabezas vanilla de FO4 es relleno (la autoridad es el BGSM). Sería cambiar
        '    un bug por otro. Se sigue por el camino de hoy: repunte inerte, pero sin regresión.
        If resolvedMaterial Is Nothing Then
            Dim shapeNameLog = If(shape.Name?.String, "")
            Logger.LogLazy(Function() $"[REPOINT] '{shapeNameLog}': sin material resuelto -> NO se corta el link al BGSM; el repunte queda inerte (igual que antes del fix).")
        Else
            ' CLON: `resolvedMaterial` es el material VIVO del render — el mismo objeto que dibuja el
            ' preview. La transcripción le escribe SkinTintAlpha, así que mutar el original le movería
            ' el shader al modelo en pantalla. El clone preserva también NpcDiffuseAlphaTest (el escritor de alfa de la cara).
            Dim mat = resolvedMaterial.Clone()
            FaceGenBuilder.TranscribeResolvedMaterialToShader(nif, shape, mat, mat.SkinTintAlpha, wetnessAsDrawn:=True)
        End If


        ' DESPUÉS de la transcripción: Save_To_Shader escribe los 8 slots y puede CREAR el texture set.
        ' Resolverlo antes daría un bloque viejo, y repuntar antes lo pisaría con los paths vanilla.
        If bsls.TextureSetRef Is Nothing OrElse bsls.TextureSetRef.Index < 0 Then Return outcome
        Dim ts = TryCast(nif.Blocks(bsls.TextureSetRef.Index), BSShaderTextureSet)
        If ts Is Nothing OrElse ts.Textures Is Nothing Then Return outcome

        ' EL HORNEADO TIENE QUE EXISTIR (22-dic): un plan que nombra archivos que no están deja la cara magenta (medido: 000EDCC6). Se pregunta por el
        ' diccionario del Data (sueltos y BA2/BSA), lo mismo que carga la vista. Faltando uno, ninguno: los canales de un horneado van juntos. SSE plegado
        ' sin sus overlays horneados: queda el camino del motor (el facetint del CK), si está.
        ' SSE sin horneado: el material resuelto nombra el facetint del NPC aunque no exista (la vista lo compone en memoria con ese nombre). Vacío = la textura
        ' por defecto del juego (EngineDefaultTextureLaw).
        Dim sinNada = Function() As RepointOutcome
                          If isSse AndAlso ts.Textures.Count > SseSlotFaceTint AndAlso Not String.IsNullOrEmpty(ts.Textures(SseSlotFaceTint)?.Content) AndAlso
                             Not FilesDictionary_class.Dictionary.ContainsKey(FO4UnifiedMaterial_Class.CorrectTexturePath(ts.Textures(SseSlotFaceTint).Content)) Then WriteSlot(ts, SseSlotFaceTint, "")
                          Return New RepointOutcome With {.SinHornear = CaraSinHorneado.Nada}
                      End Function
        If plan Is Nothing OrElse Not plan.IsUsable Then Return sinNada()
        Dim faltan = Function(plegado As Boolean) SalidasDelPlan(plan, plegado, isSse).Any(Function(r) Not FilesDictionary_class.Dictionary.ContainsKey(FO4UnifiedMaterial_Class.CorrectTexturePath(r)))
#If DEBUG Then
        ' CierreEnLoteNpcGate --mode export-scene [export-textures]'s directed mutant: the paths written without asking for the files (before 22-dec-2026)
        If NpcGateMutant.Activo("export-face-unchecked") Then faltan = Function(plegado As Boolean) False
#End If
        If faltan(False) Then Return sinNada()
        If foldOverlays AndAlso isSse AndAlso faltan(True) Then outcome.SinHornear = CaraSinHorneado.SinOverlays : foldOverlays = False
        Dim hex = plan.FaceGenLocalFormID.ToString("X8")

        If Not isSse Then
            ' ── FO4: los tres canales del bake, con prefijo Data\ ──
            ' Los slots y los nombres salen de FaceGenPaths.SalidasFo4, la MISMA tabla que recorren el plan
            ' de slots del bake y la lista de specs del packer. Acá estaban los tres escritos a mano, con la
            ' carpeta como literal: era el tercero de los "tres sitios que TIENEN que moverse juntos" que
            ' nombra el doc de FaceGenPaths, y el único que había quedado suelto en la rama de FO4 (la de
            ' SSE, más abajo, ya usaba el helper).
            For Each salidaFo4 In FaceGenPaths.SalidasFo4
                WriteSlot(ts, salidaFo4.Slot,
                          "Data\" & FaceGenPaths.CustomizacionDds(plan.OriginPlugin, plan.FaceGenLocalFormID, salidaFo4, False))
            Next
            outcome.Repointed = True
            Return outcome
        End If

        ' ── SSE: el facetint del slot 6 va SIEMPRE (existe en los dos caminos del bake) ──
        Dim tintRel = FaceGenPaths.TexturaDir(FaceGenPaths.CanalTint, plan.OriginPlugin) & hex & ".dds"
        WriteSlot(ts, SseSlotFaceTint, "data\" & tintRel)
        outcome.Repointed = True

        If Not foldOverlays Then Return outcome

        ' ── SSE plegado: el diffuse compuesto reemplaza al complexion, SIN prefijo ──
        Dim diffuseRel = FaceGenPaths.TexturaDir(FaceGenPaths.CanalDiffuse, plan.OriginPlugin) & hex & ".dds"
        WriteSlot(ts, SseSlotDiffuse, diffuseRel)

        ' El normal plegado es CONDICIONAL en el propio bake: sólo lo escribe si algún overlay aporta
        ' normal (gate HasFaceOverlayNormals, aparte del gate del diffuse). Si el bake no lo va a
        ' producir, el _msn del NIF fuente ES el correcto y pisarlo con un path muerto sería peor que
        ' no tocarlo.
        ' El gate NO es la existencia del DDS en disco: eso mira sólo loose y un _msn empaquetado en
        ' un BA2 se leería como ausente. Es el MISMO predicado que el bake (HasFaceOverlayNormals),
        ' calculado por el resolver del render y traído en el plan.
        Dim normalRel = FaceGenPaths.TexturaDir(FaceGenPaths.CanalNormal, plan.OriginPlugin) & hex & ".dds"
        If plan.BakeEmitsFoldedNormal Then
            WriteSlot(ts, SseSlotNormal, normalRel)
        End If

        Return outcome
    End Function

    ''' <summary>Las texturas del horneado que <see cref="Repoint"/> escribe con este plan, relativas a Data.</summary>
    Friend Shared Function SalidasDelPlan(plan As FaceTexturePlan, foldOverlays As Boolean, isSse As Boolean) As List(Of String)
        If Not isSse Then Return FaceGenPaths.SalidasFo4.Select(Function(s) FaceGenPaths.CustomizacionDds(plan.OriginPlugin, plan.FaceGenLocalFormID, s, False)).ToList()
        Dim r As New List(Of String) From {FaceGenPaths.TexturaDds(FaceGenPaths.CanalTint, plan.OriginPlugin, plan.FaceGenLocalFormID)}
        If foldOverlays Then
            r.Add(FaceGenPaths.TexturaDds(FaceGenPaths.CanalDiffuse, plan.OriginPlugin, plan.FaceGenLocalFormID))
            If plan.BakeEmitsFoldedNormal Then r.Add(FaceGenPaths.TexturaDds(FaceGenPaths.CanalNormal, plan.OriginPlugin, plan.FaceGenLocalFormID))
        End If
        Return r
    End Function

    ''' <summary>Escribe <paramref name="embedded"/> en el slot, agrandando la lista si hace falta
    ''' (el patrón del bake).</summary>
    Private Shared Sub WriteSlot(ts As BSShaderTextureSet, slot As Integer, embedded As String)
        While ts.Textures.Count <= slot
            ts.Textures.Add(New NiString4 With {.Content = ""})
        End While
        If ts.Textures(slot) Is Nothing Then
            ts.Textures(slot) = New NiString4 With {.Content = embedded}
        Else
            ts.Textures(slot).Content = embedded
        End If
    End Sub


End Class
