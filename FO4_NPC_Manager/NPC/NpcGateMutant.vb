#If DEBUG Then
''' <summary>DEBUG ONLY (S5 F2.1): NPC Manager's own directed-mutant switch for Tools\CierreEnLoteNpcGate (--mode assembly / headpart-list),
''' which sets <see cref="NombreDelMutante"/> by reflection (as it reads the library's gate members): NPC Manager does not see the library's
''' Fo4GBufferConstants.GateMutantOn (Friend). One name at a time; Nothing = no mutant. Not in Release.</summary>
Friend Module NpcGateMutant
    ''' <summary>The mutant in force (Nothing = none). PRIVATE: read and written only through <see cref="NombreDelMutante"/>.
    ''' <para>⛔ pre-S7 paso 6 §3r: a module member is reachable UNQUALIFIED, and in VB a loop «For Each nombre In ...» without «As» REUSES an
    ''' accessible symbol of that name instead of declaring a local: in Debug, ComparacionPorValor, PresetCategoryFilter, EditBody_Form,
    ''' EstadoAbGate (G16) and HerenciaAlDibujarGate wrote their loop values here and switched off the gate's mutant mid-run (measured:
    ''' EstadoAbGate --g18 --gate-mutant pick-sin-mapa read «WeightFat», a preset channel). Those loops now declare «As String».</para>
    ''' <para>⛔ §3s (rev6-33 of the reviewer): the field is Private and its accessor has ANOTHER name, so no loop variable «nombre» anywhere
    ''' can bind to it again (a Private member of a module is not reachable from outside it).</para></summary>
    Private Nombre As String

    ''' <summary>The mutant in force (Nothing = none). Written only by the gates (directly, or by reflection: GetProperty).</summary>
    Friend Property NombreDelMutante As String
        Get
            Return Nombre
        End Get
        Set(value As String)
            Nombre = value
        End Set
    End Property

    ''' <summary>The mutant <paramref name="mutante"/> is in force.</summary>
    Friend Function Activo(mutante As String) As Boolean
        ' several joined by «+», as the library's (Fo4GBufferConstants.GateMutantOn)
        Return Nombre IsNot Nothing AndAlso Nombre.Split("+"c).Contains(mutante, StringComparer.Ordinal)
    End Function

    ''' <summary>pre-S7 paso 4: the harness's seam (CierreEnLoteNpcGate --mode bones --vestir) - the ARMO the actor wears, each an equipped
    ''' item (the biped takes an ARMO stack only with [pila+0x24] &amp; 7 set, 0x1405237A2..A6; re_pa_npc.md C.5), in place of what the
    ''' outfit gives (MainForm.VestirParaRender); Nothing = the outfit's. The game dresses an actor in power armor from the furniture's
    ''' inventory (SwitchToPowerArmor, a Papyrus native, re_pa_npc.md A.1), which no record of the NPC holds: the view has no gesture
    ''' for it. Written only by the gate. pre-S7 paso 6, rev6-36 (U5, diseno §5.2 «--vestir v2»): each ARMO with its chain of LVLI and the
    ''' context of its result (CaminoDeLvli.Vacio = the outfit brings it directly: the null context), so the worn ARMO's context and its
    ''' transition keywords are the dressed reference's; an empty list = none.</summary>
    Friend ArmosPuestas As List(Of (Armo As UInteger, Camino As FO4_Base_Library.CaminoDeLvli))

    ''' <summary>pre-S7 paso 6, rev6-48 (revisor implementacion_paso6_r1.md:295): how many times MainForm.AtuendoDelGesto asked
    ''' OutfitResolver.PuedeSalir (a kept slot whose List level changed; every kept slot with the mutant puede-salir-siempre). Read and reset
    ''' only by EstadoAbGate --selector [atuendo-nivel].</summary>
    Friend LlamadasAPuedeSalir As Integer
End Module
#End If
