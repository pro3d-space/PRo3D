namespace PRo3D.Core

open System

open Aardvark.Base
open Aardvark.Application
open Aardvark.Geometry
open Aardvark.UI
open Aardvark.UI.Primitives
open FSharp.Data.Adaptive
open Aardvark.SceneGraph

open PRo3D.Base
open PRo3D
//open PRo3D.Versioned

type GroupsAppAction =
    | ToggleExpand          of list<Index>
    | SetActiveGroup        of Guid*list<Index>*string
    | AddGroup              of list<Index>
    | AddLeaves             of list<Index>*IndexList<Leaf>    
    | RemoveGroup           of list<Index>
    | RemoveLeaf            of Guid*list<Index> 
    | ToggleChildVisibility of Guid*list<Index> 
    | ActiveChild           of Guid*list<Index>*string
    | UpdateLeafProperties  of Leaf
    | SetGroupName          of string
    | SetChildName          of string
    | ClearGroup            of list<Index>
    | AddLeafToSelection    of list<Index>*Guid*string 
    | SingleSelectLeaf      of list<Index>*Guid*string 
    /// Plain click on a name in the annotation list: with a multi-selection it starts fresh,
    /// like a plain pick in the 3D view. See GroupsApp.plainSelectLeaf.
    | PlainSelectLeaf       of path : list<Index> * id : Guid
    /// Shift+click in a list: select every leaf of the group at `path` between the anchor
    /// (rangeAnchor, the last leaf clicked without Shift) and `id`. See GroupsApp.selectLeafRange.
    | SelectLeafRange       of path : list<Index> * id : Guid
    | ToggleGroup           of list<Index>
    | SetVisibility         of path : list<Index> * isVisible : bool
    | SetSelection          of path : list<Index> * isSelected : bool
    | SetGroupDefaultColor  of path : list<Index> * action : ColorPicker.Action
    | MoveLeaves      
    | AddAndSelectGroup     of list<Index> * Node
    | ClearSnapshotsGroup
    | ClearSelection
    | UpdateCam             of Guid
    | Nop

module GroupsApp =
                                        
    /// Walks `path` (stored innermost index first, hence the List.rev) down from `root`: the
    /// deepest node reached, and whether the whole path matched.
    let private walkPath (path : list<Index>) (root : Node) : Node * bool =
        let rec go (p : list<Index>) (node : Node) =
            match p with
            | []        -> node, true
            | x :: rest ->
                match IndexList.tryGet x node.subNodes with
                | Some n -> go rest n
                | None   -> node, false
        go (List.rev path) root

    /// The node at `path`, if the whole path exists.
    let tryGetNode (path : list<Index>) (root : Node) : Option<Node> =
        match walkPath path root with
        | n, true  -> Some n
        | _, false -> None

    /// The node at `path`; on a path that does not match the tree, the deepest node reached.
    let getNode (path : list<Index>) (root : Node) : Node =
        match walkPath path root with
        | n, true  -> n
        | n, false -> Log.error "Index list does not match tree"; n

    let collectLeaves (target : Node) =
        let rec loop (target : Node) =
            let leafIds = target.leaves |> IndexList.toList
            
            let subs = 
                target.subNodes 
                |> IndexList.toList 
                |> List.collect(fun x -> loop x)

            List.concat [leafIds; subs]

        loop target |> IndexList.ofList

    /// The group path of every leaf in the tree, in the innermost-first order the tree view
    /// builds (`i :: path`) and updateNodeAt expects. One walk, for callers that turn many ids
    /// into TreeSelections at once.
    let leafPaths (root : Node) : HashMap<Guid, list<Index>> =
        let rec loop (path : list<Index>) (n : Node) (acc : HashMap<Guid, list<Index>>) =
            let acc = n.leaves |> IndexList.fold (fun acc id -> HashMap.add id path acc) acc
            n.subNodes |> IndexList.toSeqIndexed |> Seq.fold (fun acc (i, sub) -> loop (i :: path) sub acc) acc
        loop [] root HashMap.empty

    let updateLeaf' id f model =
        let update = 
            (fun (d:option<Leaf>) ->
                match d with 
                | Some k -> Some (f k)
                | None   -> None )
          
        HashMap.alter id update model.flat    
        
    let updateLeaf id f model =
        let flat' = updateLeaf' id f model
        { model with flat = flat' }

    let replaceLeaf (l:Leaf) (m:GroupsModel) : GroupsModel =
        let f = (fun _ -> l)
        updateLeaf l.id f m        
   
    let createUpdate f (m:GroupsModel) id =
        match (m.flat |> HashMap.tryFind id) with
        | Some leaf -> HashMap.single leaf.id (f leaf)
        | None      -> HashMap.empty

    let updateLeaves leaves f model =
        let flat =
            leaves
            |> IndexList.toList
            |> List.map  (createUpdate f model)
            |> List.fold (fun a b -> HashMap.union a b) model.flat

        { model with flat = flat }

    
    let updateNodeAt (p : list<Index>) (f : Node -> Node) (t : Node) = 
        let rec go (p : list<Index>) (t : Node) =
            match p with
            | [] -> f t
            | x::rest ->
                match IndexList.tryGet x t.subNodes with
                | Some c -> { t with subNodes = IndexList.set x (go rest c) t.subNodes } //potentially slow                              
                | None   -> t
        go (List.rev p) t 
    
    let updateGroupsLookup (m:GroupsModel) =
        let rec go (n:Node) =
            let looks = n.leaves |> IndexList.map( fun x -> (x, n.name))
            let subs = 
                n.subNodes |> IndexList.collect(fun x -> go x)
            IndexList.concat [looks; subs]

        (go m.rootGroup)
        |> IndexList.toList
        |> HashMap.ofList

    /// Leaf -> the full chain of group names containing it, outermost first.
    /// Unlike `updateGroupsLookup` (which only yields the immediate parent's
    /// name) this keeps nested structure, so an exporter can write a path and an
    /// importer can rebuild the tree from it. The root group is not part of the
    /// path: leaves directly under it map to an empty list.
    let groupPathLookup (m : GroupsModel) : HashMap<Guid, list<string>> =
        let rec collect (prefix : list<string>) (n : Node) =
            [ yield! n.leaves |> IndexList.toList |> List.map (fun leaf -> leaf, prefix)
              yield! n.subNodes
                     |> IndexList.toList
                     |> List.collect (fun child -> collect (prefix @ [ child.name ]) child) ]

        collect [] m.rootGroup |> HashMap.ofList

    let updateActiveGroup (f : Node -> Node) (m : GroupsModel) =
        let root = updateNodeAt m.activeGroup.path f m.rootGroup        

        { m with rootGroup = root }

    
    let updateStructureAt (p : list<Index>) (f : Node -> Guid -> Node) (t : Node) = 
        let rec go (p : list<Index>) (t : Node)  =
            match p with
            | x::rest -> 
                match rest with
                | [] -> 
                    match IndexList.tryGet x t.subNodes with
                    | Some c -> f t c.key
                    | None -> t
                | _ -> 
                    match IndexList.tryGet x t.subNodes with
                    | Some c -> { t with subNodes = IndexList.set x (go rest c) t.subNodes }
                    | None   -> t
            | _ -> t
        go (List.rev p) t 
        
    let removeGroup (ag:Node) (id:Guid) =
        ag.subNodes |> IndexList.filter (fun x -> x.key <> id)           

    let rec repairGroupNodesGuid (tree : Node) : Node =

        let subNodes = 
            tree.subNodes
            |> IndexList.map repairGroupNodesGuid

        { tree with key = Guid.NewGuid(); subNodes = subNodes }

    /// repairGroupNodesGuid, also returning old key -> new key, for whatever refers to groups
    /// by key (geological maps, #843). A key that occurred twice maps to its first group.
    let repairGroupNodesGuidMapped (tree : Node) : Node * Map<Guid, Guid> =
        let mutable mapping = Map.empty
        let rec repair (n : Node) =
            let key = Guid.NewGuid()
            if not (Map.containsKey n.key mapping) then mapping <- Map.add n.key key mapping
            { n with key = key; subNodes = n.subNodes |> IndexList.map repair }
        let repaired = repair tree
        repaired, mapping

    // add one child to children of active group ... maybe move to active group
    let addLeafToActiveGroup (leaf:Leaf) (select:bool) model=
        let treeSelection =  
            {
                id = leaf.id
                path = model.activeGroup.path
                name = ""
            }

        let model = 
            { model with 
                flat = model.flat |> HashMap.add leaf.id leaf; 
                singleSelectLeaf = if select then Some leaf.id else None
                //selectedLeaves = model.selectedLeaves |> HashSet.add treeSelection
            }

        let func = (fun (x : Node) -> { x with leaves = x.leaves |> IndexList.prepend leaf.id })
        model |> updateActiveGroup func
           
        

    // add a list of children to children of active group
    let addLeaves path (cs : IndexList<Leaf>) model = 
        let f = (fun (x:Node) -> 
            { x with leaves = x.leaves |> IndexList.append (cs |> IndexList.map (fun x -> x.id)) })

        //add ids to group
        let root' = updateNodeAt path f model.rootGroup

        //add child nodes to flat
        let cs = 
            cs |> IndexList.toList |> List.map(fun x -> (x.id,x))|> HashMap.ofList
        
        { model with rootGroup = root'; flat = model.flat |> HashMap.union cs }    
        
    // add a list of children to the "snapshots" group
    let addLeavesToSnapshots (children : IndexList<Leaf>) model = 
        //add ids to group
        let node = 
            model.rootGroup.subNodes 
            |> IndexList.toList
            |> List.find(fun x -> x.name = "snapshots")

         //add child nodes to flat
        let mapOfChildren = children |> IndexList.toList |> List.map(fun x -> (x.id,x))|> HashMap.ofList
        let t = [{node with leaves = node.leaves |> IndexList.append (children |> IndexList.map (fun x -> x.id)) }] |> IndexList.ofList
        let root = {model.rootGroup with subNodes = t}
        let newFlat = model.flat |> HashMap.union mapOfChildren
        { model with rootGroup = root; flat = newFlat}    
               
    let removeFromSelection id path model =
        { model with selectedLeaves = model.selectedLeaves |> HashSet.remove( { id = id; path = path; name = "" } ) }
    
    /// The range anchor without `id`: a removed leaf must not start a later Shift+click range.
    let private clearAnchor (id : Guid) (anchor : Option<Guid>) =
        anchor |> Option.filter (fun a -> a <> id)

    let removeLeaf model (id:Guid) path removeFromFlat =        
        let func = (fun (x:Node) -> 
            Log.warn "[GroupsApp] removing id %A from group %A" id x.name
            { x with leaves = x.leaves |> IndexList.filter (fun id' -> id' <> id) }
        ) // TODO v5: check
        let root' = updateNodeAt path func model.rootGroup

        let m = model |> removeFromSelection id path

        if removeFromFlat then
            let flat' = m.flat |> HashMap.remove id
            { m with rootGroup = root'; flat = flat'; singleSelectLeaf = None; rangeAnchor = clearAnchor id m.rangeAnchor }
        else
            { m with rootGroup = root'; singleSelectLeaf = None; rangeAnchor = clearAnchor id m.rangeAnchor } 

    /// Removes a leaf wherever it sits in the tree, by id alone. removeLeaf needs the owning
    /// group's path and silently leaves the tree untouched on a wrong one - a hazard when the
    /// selection came from a viewport pick, whose TreeSelection carries the root path regardless
    /// of the leaf's actual group.
    let removeLeafById (id : Guid) (model : GroupsModel) =
        let rec strip (n : Node) =
            { n with
                leaves   = n.leaves |> IndexList.filter (fun leafId -> leafId <> id)
                subNodes = n.subNodes |> IndexList.map strip }
        { model with
            rootGroup        = strip model.rootGroup
            flat             = model.flat |> HashMap.remove id
            singleSelectLeaf = (match model.singleSelectLeaf with Some s when s = id -> None | s -> s)
            rangeAnchor      = clearAnchor id model.rangeAnchor
            selectedLeaves   = model.selectedLeaves |> HashSet.filter (fun ts -> ts.id <> id) }

    /// `removeLeafById` for many leaves in one walk of the tree.
    let removeLeavesById (ids : HashSet<Guid>) (model : GroupsModel) =
        if ids.IsEmpty then model
        else
            let rec strip (n : Node) =
                { n with
                    leaves   = n.leaves |> IndexList.filter (fun leafId -> not (ids |> HashSet.contains leafId))
                    subNodes = n.subNodes |> IndexList.map strip }
            { model with
                rootGroup        = strip model.rootGroup
                flat             = model.flat |> HashMap.filter (fun id _ -> not (ids |> HashSet.contains id))
                singleSelectLeaf = (match model.singleSelectLeaf with Some s when ids |> HashSet.contains s -> None | s -> s)
                rangeAnchor      = model.rangeAnchor |> Option.filter (fun a -> not (ids |> HashSet.contains a))
                selectedLeaves   = model.selectedLeaves |> HashSet.filter (fun ts -> not (ids |> HashSet.contains ts.id)) }

    /// Expands every group from the root down to the one holding leaf `id`, so the list shows
    /// it (#900: a single pick in 3D opens its folder). Groups off that path are untouched;
    /// the model comes back unchanged when no group holds the leaf.
    let expandToLeaf (id : Guid) (model : GroupsModel) : GroupsModel =
        let rec go (n : Node) : Option<Node> =
            if n.leaves |> IndexList.exists (fun _ leaf -> leaf = id) then
                Some { n with expanded = true }
            else
                n.subNodes
                |> IndexList.tryPick (fun i child -> go child |> Option.map (fun child -> i, child))
                |> Option.map (fun (i, child) -> { n with expanded = true; subNodes = n.subNodes |> IndexList.set i child })
        match go model.rootGroup with
        | Some root -> { model with rootGroup = root }
        | None      -> model

    let rec removeSelected (selection:list<TreeSelection>) (removeFromFlat:bool) (m:GroupsModel)  =
        match selection with
        | x::rest ->                
            let m' = removeLeaf m x.id x.path removeFromFlat
            removeSelected rest removeFromFlat m'
        |_ -> m
                    
    let moveChildren m =
       
        let toMove = 
            m.selectedLeaves
            |> HashSet.choose (fun x -> m.flat |> HashMap.tryFind x.id)
            |> HashSet.toSeq
            |> IndexList.ofSeq
                
        // * delete leaves in source group
        // * add leaves to destination group
        let m = 
            m
            |> removeSelected (m.selectedLeaves |> HashSet.toList) false
            |> updateActiveGroup (fun (x:Node) -> 
                let ids = (toMove |> IndexList.map(fun x -> x.id))
                { x with leaves = x.leaves |> IndexList.append ids }
            )
         
        // update selection paths
        let sel = (m.selectedLeaves |> HashSet.map( fun x -> {x with path = m.activeGroup.path }))
        { m with selectedLeaves = sel}        

    let checkSelection model =
        model.selectedLeaves 
        |> HashSet.map(fun x -> if model.flat.ContainsKey x.id then Some x else None)
        |> HashSet.choose(fun x -> x)   

    /// The range anchor, if its leaf still exists (after removing a group or clearing one).
    let checkRangeAnchor (model : GroupsModel) =
        model.rangeAnchor |> Option.filter (fun a -> HashMap.containsKey a model.flat)

    let checkLastSelected model = 
        match model.singleSelectLeaf with
        | Some x -> 
            if (model.selectedLeaves |> HashSet.filter ( fun y -> y.id = x)).IsEmpty then 
                None
            else
                Some x
        | _ -> 
            None 

    let addSingleSelectedLeaf (model:GroupsModel) (p : list<Index>) (id : Guid) (s: string) = 
        let treeSelection = { id = id; path = p; name = s }
        let single = 
            match model.singleSelectLeaf with
            | Some s -> if s = id then None else Some id
            | None -> Some id

        { model with 
            singleSelectLeaf = single; 
            activeChild      = treeSelection; 
            lastSelectedItem = SelectedItem.Child
            rangeAnchor      = Some id
            }
            
    /// Toggle one leaf in the multi-selection (the list's cube icon); an added leaf also becomes
    /// the single (green) leaf and the active child. Entries match by id - one added by a 3D pick
    /// may carry another path. Either way the leaf becomes the range anchor.
    let toggleLeafInSelection (model : GroupsModel) (p : list<Index>) (id : Guid) (s : string) =
        let isSelected = model.selectedLeaves |> HashSet.exists (fun ts -> ts.id = id)
        if isSelected then
            let singleSelect =
                match model.singleSelectLeaf with
                | Some single when single = id -> None
                | _ -> model.singleSelectLeaf
            { model with
                singleSelectLeaf = singleSelect
                selectedLeaves   = model.selectedLeaves |> HashSet.filter (fun ts -> ts.id <> id)
                rangeAnchor      = Some id }
        else
            let incomingSelection = { id = id; path = p; name = s }
            { model with
                singleSelectLeaf = Some id
                activeChild      = incomingSelection
                lastSelectedItem = SelectedItem.Child
                selectedLeaves   = HashSet.add incomingSelection model.selectedLeaves
                rangeAnchor      = Some id }

    /// Shift+click without a range: toggle `id` in the *effective* selection - the
    /// multi-selection plus the single (green) leaf. The green leaf joins the multi-selection
    /// first, so it does not look deselected when `id` becomes green (as in
    /// DrawingApp.shiftPickAnnotation, which calls this). Entries match by id; the green leaf
    /// gets its real path. `id` becomes the range anchor, so a following Shift+click spans from it.
    let shiftToggleLeaf (model : GroupsModel) (p : list<Index>) (id : Guid) : GroupsModel =
        let model =
            match model.singleSelectLeaf with
            | Some single when not (model.selectedLeaves |> HashSet.exists (fun ts -> ts.id = single)) ->
                match leafPaths model.rootGroup |> HashMap.tryFind single with
                | Some sp -> { model with selectedLeaves = HashSet.add { id = single; path = sp; name = "" } model.selectedLeaves }
                | None    -> model
            | _ -> model
        toggleLeafInSelection model p id ""

    /// Plain click (no Shift) on a leaf: in the annotation list and the 3D view. With a
    /// multi-selection it starts fresh - the multi-selection is cleared and only the clicked leaf
    /// is selected (and Delete, which removes multi plus green, then removes only what is visible
    /// as selected). Without one it is the old single select, which toggles the green leaf.
    let plainSelectLeaf (model : GroupsModel) (p : list<Index>) (id : Guid) : GroupsModel =
        if model.selectedLeaves.IsEmpty then
            addSingleSelectedLeaf model p id ""
        else
            { model with
                selectedLeaves   = HashSet.empty
                singleSelectLeaf = Some id
                activeChild      = { id = id; path = p; name = "" }
                lastSelectedItem = SelectedItem.Child
                rangeAnchor      = Some id }

    /// Shift+click in a list: the selection becomes every leaf of the group at `p` from the
    /// anchor (rangeAnchor - the last leaf clicked without Shift) to `id`, inclusive, in list
    /// order; `id` becomes the single (green) leaf and the active child (what the leaf panel's
    /// Remove acts on). The anchor stays, so a further Shift+click re-spans from it. Leaves
    /// without an entry in `flat` are skipped. Without an anchor in that group it toggles `id` in
    /// the effective selection (see shiftToggleLeaf), and `id` becomes the anchor.
    let selectLeafRange (model : GroupsModel) (p : list<Index>) (id : Guid) : GroupsModel =
        match model.rangeAnchor, tryGetNode p model.rootGroup with
        | Some anchor, Some node ->
            let leaves = IndexList.toArray node.leaves
            let mutable ai = -1
            let mutable ti = -1
            for i in 0 .. leaves.Length - 1 do
                if leaves.[i] = anchor then ai <- i
                if leaves.[i] = id then ti <- i
            if ai < 0 || ti < 0 then
                shiftToggleLeaf model p id
            else
                let lo = min ai ti
                let hi = max ai ti
                let mutable range = HashSet.empty
                for i in lo .. hi do
                    let leaf = leaves.[i]
                    if HashMap.containsKey leaf model.flat then
                        range <- HashSet.add { id = leaf; path = p; name = "" } range
                { model with
                    selectedLeaves   = range
                    singleSelectLeaf = Some id
                    activeChild      = { id = id; path = p; name = "" }
                    lastSelectedItem = SelectedItem.Child }
        | _ ->
            shiftToggleLeaf model p id

    let createEmptyGroup () = 
        {
            version      = Node.current
            name         = "newGroup"
            key          = Guid.NewGuid()
            leaves       = IndexList.Empty
            subNodes     = IndexList.Empty
            visible      = true
            expanded     = true
            defaultColor = Node.initialDefaultColor
        }

    /// Moves leaf `id` out of its group into a new subgroup `name` of that same group: a parent
    /// annotation that its generated profiles are about to join (#833). The subgroup is appended
    /// after its siblings, so every existing group path stays valid. Returns the model and the new
    /// group's path (innermost first); None when no group holds the leaf.
    let groupLeafWith (id : Guid) (name : string) (defaultColor : ColorInput) (model : GroupsModel)
            : Option<GroupsModel * list<Index>> =
        match leafPaths model.rootGroup |> HashMap.tryFind id with
        | None -> None
        | Some path ->
            match tryGetNode path model.rootGroup with
            | None -> None
            | Some owner ->
                let group =
                    { createEmptyGroup () with
                        name = name; defaultColor = defaultColor; leaves = IndexList.single id }
                let subNodes = owner.subNodes |> IndexList.add group
                let index =
                    subNodes |> IndexList.toSeqIndexed
                    |> Seq.tryPick (fun (i, n) -> if n.key = group.key then Some i else None)
                match index with
                | None -> None
                | Some index ->
                    let newPath = index :: path
                    let move (n : Node) =
                        { n with
                            leaves   = n.leaves |> IndexList.filter (fun leaf -> leaf <> id)
                            subNodes = subNodes }
                    Some ({ model with
                              rootGroup      = updateNodeAt path move model.rootGroup
                              selectedLeaves =
                                model.selectedLeaves
                                |> HashSet.map (fun ts -> if ts.id = id then { ts with path = newPath } else ts) },
                          newPath)

    let clearGroupAtRoot (model : GroupsModel) (groupName : string) =
        let node = 
            model.rootGroup.subNodes 
            |> IndexList.toList
            |> List.tryFind(fun x -> x.name = groupName)
        match node with
        | Some node ->
            let leaves =
                node
                |> collectLeaves   
            let flat=
                leaves
                |> IndexList.toList 
                |> List.fold (fun rest k -> HashMap.remove k rest) model.flat
 
            let t = [{node with leaves = IndexList.Empty}] |> IndexList.ofList
            let root = {model.rootGroup with subNodes = t}
            let m = { model with rootGroup = root; flat = flat }
            m
        | None -> model

    let removeLeavesFromGroup (group : string) (leaves : list<Guid>) (m : GroupsModel) = 
        match leaves.IsEmpty with
        | false -> 
            let node = 
                m.rootGroup.subNodes 
                |> IndexList.toList
                |> List.tryFind(fun x -> x.name = group)

            let keep oldLeaf =
              leaves 
                |> List.exists (fun deleteLeaf -> deleteLeaf = oldLeaf)
                |> not
            match node with
            | Some node ->
                let leaves = node.leaves 
                              |> IndexList.filter keep
                let node = {node with leaves = leaves}
                let flat = m.flat |> HashMap.filter (fun g x -> keep g)
                let updatedNode = {node with leaves = leaves}
                let subNodes = m.rootGroup.subNodes
                                |> IndexList.filter (fun n -> not (n.key = updatedNode.key))
                                |> IndexList.add updatedNode
                         
                let root = {m.rootGroup with subNodes = subNodes}
                { m with rootGroup = root; flat = flat }   
            | None -> 
                Log.line "[Groups] Group %s not found. Cannot delete." group
                m
        | true -> m

    let insertGroup path (group : Node) (model : GroupsModel) =        

        let func = 
            (fun (x:Node) -> 
                { x with subNodes = IndexList.add group x.subNodes })

        { model with rootGroup = updateNodeAt path func model.rootGroup; lastSelectedItem = SelectedItem.Group }

    //add one node to active group
    let addNodeToActiveGroup (node : Node) (model : GroupsModel) = 
        let activeGroup = 
            if model.activeGroup.path = List.empty then
                []
            else
                model.activeGroup.path

        insertGroup activeGroup node model

    let union (left : GroupsModel) (right : GroupsModel) : GroupsModel =
        if left.rootGroup.key = right.rootGroup.key then
            Log.line "[Groups] left and right group are identical"
            left
        else
            let merged = 
                left 
                |> insertGroup List.empty right.rootGroup
            
            { merged with
                flat = left.flat |> HashMap.union right.flat
                groupsLookup = left.groupsLookup |> HashMap.union right.groupsLookup
            }    

    let update (model : GroupsModel) (action : GroupsAppAction) =
        match action with
        | SetActiveGroup (g, p, s) -> 
            let selection = { id = g; path = p; name = s}

            { model with 
                activeGroup      = selection
                lastSelectedItem = SelectedItem.Group
                } 
        | ActiveChild (g, p, s) -> 
            { model with
                activeChild = { id = g; path = p; name = s }
                lastSelectedItem = SelectedItem.Child
                } 
        | ToggleExpand p -> 
            let func = (fun (x:Node) -> { x with expanded = not x.expanded })
            { model with rootGroup = updateNodeAt p func model.rootGroup }
        | AddGroup p -> 
            insertGroup p (createEmptyGroup()) model
        | RemoveGroup p -> 
            
            //delete from flat
            let flat' = 
                model.rootGroup 
                  |> getNode p
                  |> collectLeaves                
                  |> IndexList.toList 
                  |> List.fold (fun rest k -> HashMap.remove k rest) model.flat

            //delet from hierarchy                                
            let func = 
                fun (x:Node) (id:Guid) -> { x with subNodes = removeGroup x id }

            let root' = updateStructureAt p func model.rootGroup
            let m' = { model with rootGroup = root'; flat = flat' }

            let selection = checkSelection m'
            let last = checkLastSelected m'

            // update selection
            let newSelection = {
                id   = m'.rootGroup.key
                path = list.Empty
                name = m'.rootGroup.name}
           
            { m' with selectedLeaves = selection ; singleSelectLeaf = last; activeGroup = newSelection; rangeAnchor = checkRangeAnchor m' }

        | AddLeaves (p,cs) ->
            failwith "addchildren"
            //AddChildren p cs model
            model
        | RemoveLeaf (k,p) ->
            removeLeaf model k p true
        | ToggleChildVisibility (c,p) -> 
            model |> Groups.updateLeaf c (fun x -> Leaf.toggleVisibility x)
        | UpdateLeafProperties a ->
            Groups.replaceLeaf a model
        | SetGroupName t -> 
            let func = 
                fun (x:Node) -> { x with name = t }
          
            { model with 
                rootGroup   = updateNodeAt model.activeGroup.path func model.rootGroup
                activeGroup = { model.activeGroup with name = t }
            }
        | SetChildName t -> 
            match model.singleSelectLeaf with
            | Some id -> model |> Groups.updateLeaf id (fun x -> Leaf.setName x t)
            | None -> model
        | ClearGroup p -> 
            //failwith "clear group"

            //delete from flat
            let flat' = 
                model.rootGroup 
                  |> getNode p
                  |> collectLeaves                
                  |> IndexList.toList 
                  |> List.fold (fun rest k -> HashMap.remove k rest) model.flat

            //delet from hierarchy                                
            let func = 
                fun (x:Node) -> { x with leaves = IndexList.Empty }

            let root' = updateNodeAt p func model.rootGroup
            let m' = { model with rootGroup = root'; flat = flat' }

            let selection = checkSelection m'
            let last = checkLastSelected m'

            { m' with selectedLeaves = selection ; singleSelectLeaf = last; rangeAnchor = checkRangeAnchor m' }
        | SingleSelectLeaf (p,id,s) ->
            addSingleSelectedLeaf model p id s
        | AddLeafToSelection (p,id,s) ->
            toggleLeafInSelection model p id s
        | PlainSelectLeaf (p,id) ->
            plainSelectLeaf model p id
        | SelectLeafRange (p,id) ->
            selectLeafRange model p id
        | ToggleGroup p ->
            
            let leaves = 
                getNode p model.rootGroup |> collectLeaves

            let func = fun (x:Node) -> { x with visible = not x.visible }
            let m' = {model with rootGroup = updateNodeAt p func model.rootGroup }

            let f = (fun (k:Leaf) -> (k.setVisible (not k.visible)))
            updateLeaves leaves f m'
        | SetVisibility (p, isVisible) ->    
            let leaves = 
                  getNode p model.rootGroup |> collectLeaves

            let func = fun (x:Node) -> { x with visible = isVisible }
            let m' = {model with rootGroup = updateNodeAt p func model.rootGroup }

            let f = (fun (k:Leaf) -> (k.setVisible isVisible))
            updateLeaves leaves f m'              
        | SetSelection (p, isSelected) ->    
            let node = 
                getNode p model.rootGroup 
                //|> collectLeaves
            let leaves =
                node.leaves
                |> IndexList.toList
                |> List.map(fun x -> 
                    {
                        id = x
                        path = p
                        name = ""
                    }
                ) |> HashSet.ofList

            if isSelected then
                { model with selectedLeaves = HashSet.union model.selectedLeaves leaves }
            else
                { model with selectedLeaves = HashSet.difference model.selectedLeaves leaves }
        | SetGroupDefaultColor (p, a) ->
            let func = fun (x:Node) -> { x with defaultColor = ColorPicker.update x.defaultColor a }
            { model with rootGroup = updateNodeAt p func model.rootGroup }
        | MoveLeaves  -> 
            moveChildren model
        | ClearSelection ->
            { model with selectedLeaves = HashSet.Empty; } //singleSelectLeaf = None
        | UpdateCam id -> 
            Log.warn "[Groups] flyto %A not handled in higher level app" id
            model
        | AddAndSelectGroup (p,node) ->
            let t = insertGroup p node model   
            let selection = { id = node.key; path = p; name = node.name}

            { t with 
                activeGroup      = selection
                lastSelectedItem = SelectedItem.Group } 
        | ClearSnapshotsGroup -> 
            clearGroupAtRoot model "snapshots"
        | _ -> 
            model

    let addGroupToRoot (m : GroupsModel) (name : string) =
        let existingGroup = 
            m.rootGroup.subNodes 
                |> IndexList.toList
                |> List.tryFind(fun x -> x.name = name)
        match existingGroup with
        | Some n -> m
        | None -> 
            let newGroup = {createEmptyGroup () with name = name}
            let msg = GroupsAppAction.AddAndSelectGroup ([],newGroup)
            let surfModel = update m msg
            surfModel
    
    let mkColor (activeId : Guid) (groupId : Guid) = 
        if activeId = groupId then AVal.constant C4b.VRVisGreen else AVal.constant C4b.White
    
    let clickIconAttributes icon action =
        amap {
            let! icon = icon
            yield clazz icon
            yield onClick (fun _ -> action)
        } |> AttributeMap.ofAMap

    let activeIcon (model : AdaptiveGroupsModel)
                   (group : AdaptiveNode) =
        adaptive {
            let! activeGroup = model.activeGroup
            let! group  =  group.key
            // "circle thin" is font-awesome 4; the shipped semantic ui knows only "circle outline",
            // and silently falls back to the filled circle - making active and inactive indistinguishable
            return if (activeGroup.id = group) then "circle icon" else "circle outline icon"
        }

    /// css color fragment for group labels / folder icons in the tree view: always white
    /// (the tree renders on a dark background, hence white rather than the semantic ui default).
    /// the active group is highlighted only on its "set active" circle icon, see setActiveGroupAttributeMap.
    let treeItemColorStyle = sprintf "color: %s" (Html.color C4b.White)

    /// static style attributes for a group label, prefixed with additionalStyle
    let treeItemColorAttributes (additionalStyle : string) =
        AttributeMap.ofList [ style (additionalStyle + treeItemColorStyle) ]

    let setActiveGroupAttributeMap (path : list<Index>)
                                   (model : AdaptiveGroupsModel)
                                   (group : AdaptiveNode)
                                   (msg : GroupsAppAction -> 'a) =
        amap {
            let! icon = activeIcon model group
            yield clazz icon
            // only the circle icon that triggers SetActiveGroup is coloured, not the whole tree line:
            // green while this group is active, white otherwise (dark background)
            let! activeGroup = model.activeGroup
            let! key = group.key
            let c = if activeGroup.id = key then C4b.VRVisGreen else C4b.White
            yield style (sprintf "color: %s" (Html.color c))
            yield onClick (fun _ ->
                let setActive =
                    GroupsAppAction.SetActiveGroup (AVal.force group.key, path, AVal.force group.name)
                msg setActive)
        } |> AttributeMap.ofAMap

    let viewSelectionButtons =
        // Html.table [
        div [] [
            div [clazz "ui buttons inverted"] [
                
                button [clazz "ui icon button"; attribute "data-content" "Move Selection"; onMouseClick (fun _ -> MoveLeaves)] [
                    i [clazz "Move icon"] [] ] |> UI.wrapToolTip DataPosition.Top "Move Selection"                
            ]
            div [clazz "ui buttons inverted"] [                
                button [clazz "ui icon button"; attribute "data-content" "Clear Selection"; onMouseClick (fun _ -> ClearSelection)] [
                            i [clazz "Remove icon"] [] ] |> UI.wrapToolTip DataPosition.Top "Clear Selection"                
            ] 
        ]

    let viewUI (model : AdaptiveGroupsModel) =   
        let ts = model.activeGroup
        require GuiEx.semui (
            Html.table [                            
                Html.row "Change Groupname:" [Html.SemUi.textBox (ts |> AVal.map (fun x -> x.name)) SetGroupName ]
                //div [clazz "ui buttons inverted"] [
                //    onBoot "$('#__ID__').popup({inline:true,hoverable:true});" (
                //        button [clazz "ui icon button"; attribute "data-content" "Remove Group"; onMouseClick (fun _ -> RemoveGroup (ts |> AVal.map (fun x -> x.path) |> AVal.force))] [ //
                //                i [clazz "remove icon red"] [] ] 
                //    )
                //] 
            ]
        )

    let viewSelected (view : AdaptiveLeafCase -> DomNode<'a>) (lifter : 'a -> 'b) (model : AdaptiveGroupsModel) : aval<DomNode<'b>> = 
        adaptive {
            let! selected = model.singleSelectLeaf
            match selected with
                | Some guid -> 
                    match! AMap.tryFind guid model.flat with
                    | None -> return div [] []
                    | Some item -> 
                        return view item |> UI.map lifter
                | None ->
                    return div [] [] 
        }

    let deleteLeaf (ts:TreeSelection) =
        Html.table [                            
                div [clazz "ui buttons inverted"] [
                    onBoot "$('#__ID__').popup({inline:true,hoverable:true});" (
                        button [clazz "ui icon button"; onMouseClick (fun _ -> RemoveLeaf (ts.id,ts.path))] [
                                i [clazz "remove icon red"] [] ] |> UI.wrapToolTip DataPosition.Right "Remove"
                    )
                ] 
            ]

    let deleteClearGroup (ts:TreeSelection) =
        Html.table [                            
                div [clazz "ui buttons inverted"] [
                    //onBoot "$('#__ID__').popup({inline:true,hoverable:true});" (
                        button [clazz "ui icon button"; attribute "data-content" "Remove Group"; onMouseClick (fun _ -> RemoveGroup ts.path)] [ //
                                i [clazz "remove icon red"] [] ] |> UI.wrapToolTip DataPosition.Right "Remove Group"
                    //)
                ] 
                div [clazz "ui buttons inverted"] [
                    //onBoot "$('#__ID__').popup({inline:true,hoverable:true});" (
                        button [clazz "ui icon button"; attribute "data-content" "Clear Group"; onMouseClick (fun _ -> ClearGroup ts.path)] [ //
                                i [clazz "remove circle icon"] [] ] |> UI.wrapToolTip DataPosition.Right "Clear Group"
                    //)
                ] 
            ]

    let viewGroupButtons (ts:TreeSelection)  =
        require GuiEx.semui (
                Html.table [
                     Html.row "Remove/Clear:" [deleteClearGroup ts]
                     Html.row "Selection:" [ viewSelectionButtons ]
                ]
            )

    let viewLeafButtons (ts:TreeSelection)  =
        require GuiEx.semui (
                Html.table [
                     Html.row "Remove:" [deleteLeaf ts]
                     Html.row "Selection:" [ viewSelectionButtons ]                     
                ]
            )

    let showNothing : DomNode<Action> = 
        require GuiEx.semui (div [] [])

