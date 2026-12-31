# Generated Civil 3D tool reference

Generated from the runtime manifest for civil3d-mcp 4.0.1. Do not edit by hand.

- Catalog entries: 207
- Domains: 31

| Tool | Domain | Operations | Plugin methods | Safe retry |
|---|---|---|---|---|
| `civil3d_alignment` | alignment | list, get, pi_table, station_to_point, point_to_station, create, create_curb_return, export_landxml, delete, report, add_tangent, add_curve, add_spiral, delete_entity, set_station_equation, get_station_offset, offset_create, widen_transition | listAlignments, getAlignment, alignmentPiTable, alignmentStationToPoint, alignmentPointToStation, createAlignment, createCurbReturn, exportLandXml, deleteAlignment, alignmentSampleStations, alignmentAddTangent, alignmentAddCurve, alignmentAddSpiral, alignmentDeleteEntity, alignmentSetStationEquation, alignmentGetStationOffset, alignmentOffsetCreate, alignmentWidenTransition | no |
| `civil3d_alignment_add_spiral` | alignment | — | alignmentAddSpiral | no |
| `civil3d_alignment_add_tangent` | alignment | — | alignmentAddTangent | no |
| `civil3d_alignment_delete_entity` | alignment | — | alignmentDeleteEntity | no |
| `civil3d_alignment_get_station_offset` | alignment | — | alignmentGetStationOffset | yes |
| `civil3d_alignment_offset_create` | alignment | — | alignmentOffsetCreate | no |
| `civil3d_alignment_report` | alignment | — | getAlignment, alignmentSampleStations | yes |
| `civil3d_alignment_set_station_equation` | alignment | — | alignmentSetStationEquation | no |
| `civil3d_alignment_widen_transition` | alignment | — | alignmentWidenTransition | no |
| `civil3d_intersection` | alignment | list, get, create | listIntersections, getIntersection, createIntersection | no |
| `civil3d_intersection_get` | alignment | — | getIntersection | yes |
| `civil3d_intersection_list` | alignment | — | listIntersections | yes |
| `civil3d_superelevation` | alignment | get, calculate, set_station, design_check, report | getSuperelevation, calculateSuperelevation, setSuperelevationStation, checkSuperelevationDesign, generateSuperelevationReport | no |
| `civil3d_superelevation_design_check` | alignment | — | checkSuperelevationDesign | yes |
| `civil3d_superelevation_get` | alignment | — | getSuperelevation | yes |
| `civil3d_superelevation_report` | alignment | — | generateSuperelevationReport | no |
| `civil3d_assembly` | assembly | list, get, create, create_subassembly, edit, import_subassembly, import_assembly | listAssemblies, getAssembly, createAssembly, createSubassembly, editAssembly, importSubassembly, importAssembly | no |
| `civil3d_assembly_create` | assembly | — | createAssembly | no |
| `civil3d_assembly_edit` | assembly | — | editAssembly | no |
| `civil3d_subassembly_create` | assembly | — | createSubassembly | no |
| `civil3d_coordinate_system` | coordinate_system | info, transform, georeference_report | getCoordinateSystemInfo, transformCoordinates, georeferenceReport | yes |
| `civil3d_corridor` | corridor | list, get, create, rebuild, get_surfaces, get_feature_lines, section_at, shape_quantities, compute_volumes, summary, target_mapping_get, target_mapping_set, region_add, region_edit, region_delete, surface_add, regions_add, transitions_get, transitions_set, stakeout_list, edge_check, earthwork_by_code, overrides_get, overrides_set | listCorridors, getCorridor, createCorridor, rebuildCorridor, getCorridorSurfaces, getCorridorFeatureLines, getCorridorSection, getCorridorShapeQuantities, computeCorridorVolumes, getCorridorTargetMappings, setCorridorTargetMappings, addCorridorRegion, editCorridorRegion, deleteCorridorRegion, corridorAddSurface, addCorridorRegions, getCorridorTransitions, setCorridorTransitions, getCorridorStakeout, checkCorridorEdge, getCorridorEarthwork, getCorridorOverrides, setCorridorOverrides | no |
| `civil3d_corridor_region_add` | corridor | — | addCorridorRegion | no |
| `civil3d_corridor_region_delete` | corridor | — | deleteCorridorRegion | no |
| `civil3d_corridor_summary` | corridor | — | getCorridor, getCorridorSurfaces, computeCorridorVolumes | yes |
| `civil3d_corridor_target_mapping_get` | corridor | — | getCorridorTargetMappings | yes |
| `civil3d_corridor_target_mapping_set` | corridor | — | setCorridorTargetMappings | no |
| `civil3d_cost_estimation` | cost_estimation | pay_items_export, material_cost_estimate | exportPayItems, calculateMaterialCostEstimate | no |
| `civil3d_material_cost_estimate` | cost_estimation | — | calculateMaterialCostEstimate | no |
| `civil3d_pay_items_export` | cost_estimation | — | exportPayItems | no |
| `civil3d_detention` | detention | basin_size_calculate, stage_storage | calculateDetentionBasinSize, calculateDetentionStageStorage | yes |
| `civil3d_detention_basin_size_calculate` | detention | — | calculateDetentionBasinSize | yes |
| `civil3d_detention_stage_storage` | detention | — | calculateDetentionStageStorage | yes |
| `civil3d_docs` | docs | list_tool_capabilities, orchestrate | — | yes |
| `civil3d_orchestrate` | docs | — | — | yes |
| `list_tool_capabilities` | docs | — | — | yes |
| `civil3d_drawing` | drawing | info, new, save, undo, redo, history, select, settings, selected_objects_info, list_object_types, list_open, switch, open, command_line, view_image, summary, find_text, replace_text, check_fonts, block_attributes, set_block_attributes, attach_image, show_findings | getDrawingInfo, newDrawing, saveDrawing, undoDrawing, getUndoCheck, redoDrawing, getUndoHistory, selectObjects, getDrawingSettings, getSelectedCivilObjectsInfo, listCivilObjectTypes, listOpenDrawings, activateDrawing, openDrawing, getCommandLine, getViewImage, summarizeDrawing, findDrawingText, replaceDrawingText, checkFonts, listBlockAttributes, setBlockAttributes, attachImage, showFindings | no |
| `get_drawing_info` | drawing | — | getDrawingInfo | yes |
| `get_selected_civil_objects_info` | drawing | — | getSelectedCivilObjectsInfo | yes |
| `list_civil_object_types` | drawing | — | listCivilObjectTypes | yes |
| `acad_create_3dpolyline` | geometry | — | create3dPolyline | no |
| `acad_create_mtext` | geometry | — | createMText | no |
| `acad_create_polyline` | geometry | — | createPolyline | no |
| `acad_create_text` | geometry | — | createText | no |
| `civil3d_cogo_curve_solve` | geometry | — | cogoCurveSolve | yes |
| `civil3d_cogo_direction_distance` | geometry | — | cogoDirectionDistance | yes |
| `civil3d_cogo_inverse` | geometry | — | cogoInverse | yes |
| `civil3d_cogo_traverse` | geometry | — | cogoTraverse | yes |
| `civil3d_geometry` | geometry | cogo_inverse, cogo_direction_distance, cogo_traverse, cogo_curve_solve, create_line_segment, create_polyline, create_3dpolyline, create_text, create_mtext | cogoInverse, cogoDirectionDistance, cogoTraverse, cogoCurveSolve, createLineSegment, createPolyline, create3dPolyline, createText, createMText | no |
| `create_line_segment` | geometry | — | createLineSegment | no |
| `civil3d_feature_line` | grading | list, get, export_as_polyline | listFeatureLines, getFeatureLine, exportFeatureLineAsPolyline | no |
| `civil3d_feature_line_create` | grading | — | createFeatureLine | no |
| `civil3d_grading` | grading | group_list, list, create, delete, criteria_list, feature_line_list, feature_line_get, feature_line_export_as_polyline, feature_line_create, feature_line_elevations_from_surface | listGradingGroups, listGradings, createGrading, deleteGrading, listGradingCriteria, listFeatureLines, getFeatureLine, exportFeatureLineAsPolyline, createFeatureLine, setFeatureLineElevationsFromSurface | no |
| `civil3d_grading_create` | grading | — | createGrading | no |
| `civil3d_grading_criteria_list` | grading | — | listGradingCriteria | yes |
| `civil3d_grading_group_list` | grading | — | listGradingGroups | yes |
| `civil3d_help` | help | search, search_online, search_installed, search_videos, get_topic, status, reindex | — | yes |
| `civil3d_catchment` | hydrology | list_catchment_groups, get_catchment_group, list_catchments, get_catchment_properties, set_catchment_properties, copy_catchment_to_group, get_catchment_flow_path, get_catchment_boundary | listCatchmentGroups, getCatchmentGroup, listCatchments, getCatchmentProperties, setCatchmentProperties, copyCatchmentToGroup, getCatchmentFlowPath, getCatchmentBoundary | no |
| `civil3d_hydrology` | hydrology | list_capabilities, trace_flow_path, find_low_point, estimate_runoff, delineate_watershed, calculate_catchment_area, list_catchment_groups, get_catchment_group, list_catchments, get_catchment_properties, set_catchment_properties, copy_catchment_to_group, get_catchment_flow_path, get_catchment_boundary, list_tc_methods, calculate_tc, generate_hydrograph, list_ssa_capabilities, export_stm, import_stm, open_storm_sanitary_analysis, watershed_runoff_workflow, runoff_detention_workflow, runoff_pipe_workflow | listHydrologyCapabilities, traceHydrologyFlowPath, findHydrologyLowPoint, estimateHydrologyRunoff, delineateWatershed, calculateCatchmentArea, listCatchmentGroups, getCatchmentGroup, listCatchments, getCatchmentProperties, setCatchmentProperties, copyCatchmentToGroup, getCatchmentFlowPath, getCatchmentBoundary, listTcMethods, calculateTimeOfConcentration, generateHydrograph, listSsaCapabilities, exportStm, importStm, openStormSanitaryAnalysis, watershedRunoffWorkflow, runoffDetentionWorkflow, runoffPipeWorkflow | no |
| `civil3d_hydrology_runoff_detention_workflow` | hydrology | — | runoffDetentionWorkflow | yes |
| `civil3d_hydrology_runoff_pipe_workflow` | hydrology | — | runoffPipeWorkflow | yes |
| `civil3d_hydrology_watershed_runoff_workflow` | hydrology | — | watershedRunoffWorkflow | yes |
| `civil3d_stm` | hydrology | list_ssa_capabilities, export_stm, import_stm, open_storm_sanitary_analysis | listSsaCapabilities, exportStm, importStm, openStormSanitaryAnalysis | no |
| `civil3d_time_of_concentration` | hydrology | list_tc_methods, calculate_tc, generate_hydrograph | listTcMethods, calculateTimeOfConcentration, generateHydrograph | yes |
| `civil3d_job` | job | start, status, cancel | startJob, getJobStatus, cancelJob | no |
| `civil3d_parcel` | parcel | list_sites, create_site, list, get, create, edit, lot_line_adjust, report, export_report | listParcelSites, createSite, listParcels, getParcel, createParcel, editParcel, adjustParcelLotLine, reportParcels | no |
| `civil3d_parcel_create` | parcel | — | createParcel | no |
| `civil3d_parcel_edit` | parcel | — | editParcel | no |
| `civil3d_parcel_lot_line_adjust` | parcel | — | adjustParcelLotLine | no |
| `civil3d_parcel_report` | parcel | report, export_report | reportParcels | no |
| `civil3d_pipe` | pipe | list, get, get_pipe, get_structure, check_interference, create, add_pipe, add_structure, catalog_list, calculate_hgl, hydraulic_analysis, get_structure_properties, size_network, automate_profile_view, add_to_profile_view, list_pressure_networks, get_pressure_network, create_pressure_network, build_pressure_network, delete_pressure_network, assign_pressure_parts_list, add_pressure_run, set_pressure_cover, validate_pressure_network, export_pressure_network, add_pressure_pipe, get_pressure_pipe_properties, resize_pressure_pipe, add_pressure_fitting, get_pressure_fitting_properties, add_pressure_appurtenance, connect_pressure_networks, export_storm_sewers, set_pipe_inverts | listPipeNetworks, getPipeNetwork, getPipe, getStructure, checkPipeNetworkInterference, createPipeNetwork, addPipeToNetwork, addStructureToNetwork, listPipePartsCatalog, calculatePipeNetworkHgl, analyzePipeNetworkHydraulics, getPipeStructureProperties, resizePipeInNetwork, listProfiles, createProfileFromSurface, profileViewCreate, profileViewAddPipeParts, listPressureNetworks, getPressureNetworkInfo, createPressureNetwork, buildPressureNetwork, deletePressureNetwork, assignPressurePartsList, addPressureRun, setPressureNetworkCover, validatePressureNetwork, exportPressureNetwork, addPressurePipe, getPressurePipeProperties, resizePressurePipe, addPressureFitting, getPressureFittingProperties, addPressureAppurtenance, connectPressureNetworks, exportStormSewers, setPipeInverts | no |
| `civil3d_pipe_catalog` | pipe | — | listPipePartsCatalog | yes |
| `civil3d_pipe_hydraulic_analysis` | pipe | — | analyzePipeNetworkHydraulics | yes |
| `civil3d_pipe_network` | pipe | list, get, get_pipe, get_structure, check_interference | listPipeNetworks, getPipeNetwork, getPipe, getStructure, checkPipeNetworkInterference | yes |
| `civil3d_pipe_network_edit` | pipe | create, add_pipe, add_structure | createPipeNetwork, addPipeToNetwork, addStructureToNetwork | no |
| `civil3d_pipe_network_hgl_calculate` | pipe | — | calculatePipeNetworkHgl | yes |
| `civil3d_pipe_network_size` | pipe | — | getPipeNetwork, listPipePartsCatalog, resizePipeInNetwork | no |
| `civil3d_pipe_profile_view_automation` | pipe | — | getPipeNetwork, listProfiles, createProfileFromSurface, profileViewCreate, profileViewAddPipeParts | no |
| `civil3d_pipe_structure_properties` | pipe | — | getPipeStructureProperties | yes |
| `civil3d_pressure_appurtenance_add` | pipe | — | addPressureAppurtenance | no |
| `civil3d_pressure_fitting_add` | pipe | — | addPressureFitting | no |
| `civil3d_pressure_fitting_get_properties` | pipe | — | getPressureFittingProperties | yes |
| `civil3d_pressure_network_assign_parts_list` | pipe | — | assignPressurePartsList | no |
| `civil3d_pressure_network_create` | pipe | — | createPressureNetwork | no |
| `civil3d_pressure_network_delete` | pipe | — | deletePressureNetwork | no |
| `civil3d_pressure_network_export` | pipe | — | exportPressureNetwork | yes |
| `civil3d_pressure_network_get_info` | pipe | — | getPressureNetworkInfo | yes |
| `civil3d_pressure_network_list` | pipe | — | listPressureNetworks | yes |
| `civil3d_pressure_network_validate` | pipe | — | validatePressureNetwork | yes |
| `civil3d_pressure_pipe_add` | pipe | — | addPressurePipe | no |
| `civil3d_pressure_pipe_get_properties` | pipe | — | getPressurePipeProperties | yes |
| `civil3d_pressure_pipe_resize` | pipe | — | resizePressurePipe | no |
| `civil3d_plan_production` | plan_production | sheet_set_list, sheet_set_get_info, sheet_set_create, sheet_add, sheet_get_properties, sheet_view_create, sheet_view_set_scale, sheet_view_edit, layout_edit, sheet_points, sheet_publish_pdf, sheet_set_export, view_frames_list, view_frames_create, plan_profile_sheet_create, section_sheets_create, layout_create, page_setup_edit, sheet_set_title_block | listSheetSets, getSheetSetInfo, createSheetSet, addSheet, getSheetProperties, createSheetView, setSheetViewScale, editSheetView, editLayout, convertSheetPoints, publishSheetPdf, exportSheetSet, listViewFrames, createViewFrames, createPlanProfileSheet, createSectionSheets, createLayout, editPageSetup, setSheetTitleBlock | no |
| `civil3d_plan_profile_sheet_create` | plan_production | — | createPlanProfileSheet | no |
| `civil3d_sheet_add` | plan_production | — | addSheet | no |
| `civil3d_sheet_get_properties` | plan_production | — | getSheetProperties | yes |
| `civil3d_sheet_publish_pdf` | plan_production | — | publishSheetPdf | no |
| `civil3d_sheet_set_create` | plan_production | — | createSheetSet | no |
| `civil3d_sheet_set_export` | plan_production | — | exportSheetSet | no |
| `civil3d_sheet_set_get_info` | plan_production | — | getSheetSetInfo | yes |
| `civil3d_sheet_set_list` | plan_production | — | listSheetSets | yes |
| `civil3d_sheet_view_create` | plan_production | — | createSheetView | no |
| `civil3d_sheet_view_set_scale` | plan_production | — | setSheetViewScale | no |
| `civil3d_health` | plugin | — | getCivil3DHealth | yes |
| `civil3d_session` | plugin | list, use, unlock | unlockSession | yes |
| `civil3d_point` | point | list, get, create, list_groups, import, import_file, list_formats, delete, group_create, group_update, group_delete, export, transform | listCogoPoints, getCogoPoint, createCogoPoints, listPointGroups, importCogoPoints, importPointFile, listPointFileFormats, deleteCogoPoints, createPointGroup, updatePointGroup, deletePointGroup, exportCogoPoints, transformCogoPoints | no |
| `civil3d_point_export` | point | — | exportCogoPoints | yes |
| `civil3d_point_group_create` | point | — | createPointGroup | no |
| `civil3d_point_group_delete` | point | — | deletePointGroup | no |
| `civil3d_point_group_update` | point | — | updatePointGroup | no |
| `civil3d_point_transform` | point | — | transformCogoPoints | no |
| `create_cogo_point` | point | — | createCogoPoints | no |
| `civil3d_profile` | profile | list, get, get_elevation, sample_elevations, compare, create_from_surface, create_layout, delete, report, add_pvi, add_pvis, edit_pvis, delete_pvi, add_curve, set_grade, check_k_values, view_create, view_band_set | listProfiles, getProfile, getProfileElevation, sampleProfileElevations, compareProfiles, createProfileFromSurface, createLayoutProfile, deleteProfile, profileAddPvi, profileAddPvis, profileEditPvis, profileDeletePvi, profileAddCurve, profileSetGrade, profileCheckKValues, profileViewCreate, profileViewBandSet | no |
| `civil3d_profile_add_curve` | profile | — | profileAddCurve | no |
| `civil3d_profile_add_pvi` | profile | — | profileAddPvi | no |
| `civil3d_profile_check_k_values` | profile | — | profileCheckKValues | yes |
| `civil3d_profile_delete_pvi` | profile | — | profileDeletePvi | no |
| `civil3d_profile_get_elevation` | profile | — | getProfileElevation | yes |
| `civil3d_profile_report` | profile | — | getProfile, sampleProfileElevations | yes |
| `civil3d_profile_set_grade` | profile | — | profileSetGrade | no |
| `civil3d_profile_view_band_set` | profile | — | profileViewBandSet | no |
| `civil3d_profile_view_create` | profile | — | profileViewCreate | no |
| `civil3d_data_shortcut` | project | list, sync, create_reference | listDataShortcuts, syncDataShortcuts, createDataShortcutReference | no |
| `civil3d_data_shortcut_create` | project | — | createDataShortcut | no |
| `civil3d_data_shortcut_promote` | project | — | promoteDataShortcut | no |
| `civil3d_data_shortcut_reference` | project | — | referenceDataShortcut | no |
| `civil3d_data_shortcut_sync` | project | — | syncDataShortcuts | no |
| `civil3d_project` | project | data_shortcut_list, data_shortcut_create, data_shortcut_promote, data_shortcut_reference, data_shortcut_sync, data_shortcut_create_reference | listDataShortcuts, createDataShortcut, promoteDataShortcut, referenceDataShortcut, syncDataShortcuts, createDataShortcutReference | no |
| `civil3d_qc` | qc | audit_drawing, check_alignment, check_profile, check_corridor, check_pipe_network, check_surface, generate_report, clearance_check | qcAuditDrawing, qcCheckAlignment, qcCheckProfile, qcCheckCorridor, qcCheckPipeNetwork, qcCheckSurface, qcReportGenerate, qcClearanceCheck | no |
| `civil3d_qc_check_alignment` | qc | — | qcCheckAlignment | yes |
| `civil3d_qc_check_corridor` | qc | — | qcCheckCorridor | yes |
| `civil3d_qc_check_pipe_network` | qc | — | qcCheckPipeNetwork | yes |
| `civil3d_qc_check_profile` | qc | — | qcCheckProfile | yes |
| `civil3d_qc_check_surface` | qc | — | qcCheckSurface | yes |
| `civil3d_qc_report_generate` | qc | — | qcReportGenerate | no |
| `civil3d_qty_alignment_lengths` | quantity_takeoff | — | qtyAlignmentLengths | yes |
| `civil3d_qty_corridor_volumes` | quantity_takeoff | — | qtyCorridorVolumes | yes |
| `civil3d_qty_earthwork_by_sections` | quantity_takeoff | — | qtyEarthworkBySections | yes |
| `civil3d_qty_earthwork_summary` | quantity_takeoff | — | qtyEarthworkSummary | yes |
| `civil3d_qty_export_to_csv` | quantity_takeoff | — | qtyExportToCsv | no |
| `civil3d_qty_material_lists` | quantity_takeoff | — | qtyMaterialListGet | yes |
| `civil3d_qty_parcel_areas` | quantity_takeoff | — | qtyParcelAreas | yes |
| `civil3d_qty_pipe_network_lengths` | quantity_takeoff | — | qtyPipeNetworkLengths | yes |
| `civil3d_qty_point_count_by_group` | quantity_takeoff | — | qtyPointCountByGroup | yes |
| `civil3d_qty_pressure_network_lengths` | quantity_takeoff | — | qtyPressureNetworkLengths | yes |
| `civil3d_qty_surface_volume` | quantity_takeoff | — | qtySurfaceVolume | yes |
| `civil3d_quantity_takeoff` | quantity_takeoff | surface_volume, pipe_network_lengths, pressure_network_lengths, parcel_areas, alignment_lengths, point_count_by_group, export_to_csv, earthwork_summary, earthwork_by_sections, corridor_volumes, material_lists, compute_materials | qtySurfaceVolume, qtyPipeNetworkLengths, qtyPressureNetworkLengths, qtyParcelAreas, qtyAlignmentLengths, qtyPointCountByGroup, qtyExportToCsv, qtyEarthworkSummary, qtyEarthworkBySections, qtyCorridorVolumes, qtyMaterialListGet, qtyComputeMaterials | no |
| `civil3d_report` | report | list, page | — | yes |
| `acad_command` | scripting | — | runAcadCommand | no |
| `civil3d_execute` | scripting | — | executeCode | no |
| `civil3d_memory` | scripting | record, search, remove | — | yes |
| `civil3d_practices` | scripting | list, search, add, update, remove | — | yes |
| `civil3d_preferences` | scripting | list, add, update, remove | — | yes |
| `civil3d_project_notes` | scripting | overview, search, file, entity, timeline, locate, latest, checks, changes, list, link, unlink, add, update, remove, files, read, lessons, lesson_read, lesson_write | — | yes |
| `civil3d_query` | scripting | — | queryCode | yes |
| `civil3d_script` | scripting | save, list, get, run, delete, compile, status, api | scriptSave, scriptList, scriptGet, scriptRun, scriptDelete, compileCode, getScriptingStatus, apiLookup | no |
| `civil3d_skills` | scripting | list, search, read, write, append_version_section, retire | — | no |
| `civil3d_section` | section | list_sample_lines, get_section_data, create_sample_lines, view_create, view_list, view_update_style, view_group_create, view_export | listSampleLineGroups, getSectionData, createSampleLines, createSectionViews, listSectionViews, updateSectionViewStyles, createSectionViewGroup, exportSectionData | no |
| `civil3d_section_view_create` | section | — | createSectionViews | no |
| `civil3d_section_view_export` | section | — | exportSectionData | no |
| `civil3d_section_view_group_create` | section | — | createSectionViewGroup | no |
| `civil3d_section_view_list` | section | — | listSectionViews | yes |
| `civil3d_section_view_update_style` | section | — | updateSectionViewStyles | no |
| `civil3d_sight_distance` | sight_distance | calculate, stopping_distance_check | calculateSightDistance, checkStoppingDistance | yes |
| `civil3d_sight_distance_calculate` | sight_distance | — | calculateSightDistance | yes |
| `civil3d_stopping_distance_check` | sight_distance | — | checkStoppingDistance | yes |
| `civil3d_slope_analysis` | slope_analysis | geometry_calculate | calculateSlopeGeometry | yes |
| `civil3d_slope_geometry_calculate` | slope_analysis | — | calculateSlopeGeometry | yes |
| `civil3d_label` | standards | list, add, list_styles | listLabels, addLabel, listLabelStyles | no |
| `civil3d_qc_check_drawing_standards` | standards | — | qcCheckDrawingStandards | yes |
| `civil3d_qc_check_labels` | standards | — | qcCheckLabels | yes |
| `civil3d_qc_fix_drawing_standards` | standards | — | qcFixDrawingStandards | no |
| `civil3d_standards` | standards | label_list, label_add, label_set_text, label_list_styles, style_list, style_get, lookup, check_labels, check_drawing_standards, fix_drawing_standards | listLabels, addLabel, setLabelText, listLabelStyles, listStyles, getStyle, qcCheckLabels, qcCheckDrawingStandards, qcFixDrawingStandards | no |
| `civil3d_standards_lookup` | standards | — | — | yes |
| `civil3d_style` | standards | list, get | listStyles, getStyle | yes |
| `civil3d_surface` | surface | volume_to_elevation, definition_get, deviation_check, add_breaklines_from_objects, add_contours_from_objects, add_boundary_from_object, swap_edges, check_edge_swaps, edit_boundary, update_boundaries, paste, set_analysis, build_options_get, build_options_set, breaklines_from_points, list, get, get_elevation, get_elevation_along, get_statistics, create, delete, add_points, add_breakline, add_boundary, extract_contours, compute_volume, volume_calculate, volume_report, volume_by_region, analyze_slope, analyze_elevation, analyze_directions, watershed_add, contour_interval_set, statistics_get, sample_elevations, create_from_dem, comparison_workflow, drainage_workflow | getSurfaceVolumeToElevation, getSurfaceDefinition, surfaceDeviationCheck, surfaceAddBreaklinesFromObjects, surfaceAddContoursFromObjects, surfaceAddBoundaryFromObject, surfaceSwapEdges, surfaceCheckEdgeSwaps, surfaceEditBoundary, surfaceUpdateBoundaries, surfacePaste, surfaceSetAnalysis, getSurfaceBuildOptions, setSurfaceBuildOptions, surfaceBreaklinesFromPoints, listSurfaces, getSurface, getSurfaceElevation, getSurfaceElevationsAlong, getSurfaceStatistics, createSurface, deleteSurface, addSurfacePoints, addSurfaceBreakline, addSurfaceBoundary, extractSurfaceContours, computeSurfaceVolume, calculateSurfaceVolume, getSurfaceVolumeReport, calculateSurfaceVolumeByRegion, analyzeSurfaceSlope, analyzeSurfaceElevation, analyzeSurfaceDirections, addSurfaceWatershed, setSurfaceContourInterval, getSurfaceStatisticsDetailed, sampleSurfaceElevations, createSurfaceFromDem, traceHydrologyFlowPath, estimateHydrologyRunoff | no |
| `civil3d_surface_analyze_directions` | surface | — | analyzeSurfaceDirections | yes |
| `civil3d_surface_analyze_elevation` | surface | — | analyzeSurfaceElevation | yes |
| `civil3d_surface_analyze_slope` | surface | — | analyzeSurfaceSlope | yes |
| `civil3d_surface_comparison_workflow` | surface | — | getSurface, computeSurfaceVolume | yes |
| `civil3d_surface_contour_interval_set` | surface | — | setSurfaceContourInterval | no |
| `civil3d_surface_create_from_dem` | surface | — | createSurfaceFromDem | no |
| `civil3d_surface_drainage_workflow` | surface | — | getSurface, traceHydrologyFlowPath, getSurfaceElevationsAlong, estimateHydrologyRunoff | yes |
| `civil3d_surface_edit` | surface | add_points, add_breakline, add_boundary, extract_contours, compute_volume | addSurfacePoints, addSurfaceBreakline, addSurfaceBoundary, extractSurfaceContours, computeSurfaceVolume | no |
| `civil3d_surface_sample_elevations` | surface | — | sampleSurfaceElevations | yes |
| `civil3d_surface_statistics_get` | surface | — | getSurfaceStatisticsDetailed | yes |
| `civil3d_surface_volume_by_region` | surface | — | calculateSurfaceVolumeByRegion | yes |
| `civil3d_surface_volume_calculate` | surface | — | calculateSurfaceVolume | yes |
| `civil3d_surface_volume_report` | surface | — | getSurfaceVolumeReport | yes |
| `civil3d_surface_watershed_add` | surface | — | addSurfaceWatershed | no |
| `civil3d_survey` | survey | database_list, database_create, network_list, network_create, point_list, point_add, setup_add, figure_list, figure_get, figure_create, observation_list, network_check, landxml_points, add_to_drawing | listSurveyDatabases, createSurveyDatabase, listSurveyNetworks, createSurveyNetwork, listSurveyPoints, addSurveyPoint, addSurveySetup, listSurveyFigures, getSurveyFigure, createSurveyFigure, listSurveyObservations, checkSurveyNetwork, addSurveyLandXmlPoints, addSurveyToDrawing | no |
| `civil3d_survey_database_list` | survey | — | listSurveyDatabases | yes |
| `civil3d_survey_figure_get` | survey | — | getSurveyFigure | yes |
| `civil3d_survey_figure_list` | survey | — | listSurveyFigures | yes |
| `civil3d_survey_observation_list` | survey | — | listSurveyObservations | yes |
| `civil3d_workflow` | workflow | corridor_qc_report, grading_surface_volume, surface_comparison_report, data_shortcut_publish_sync, data_shortcut_reference_sync, project_startup, project_reference_setup, drawing_readiness_audit, pipe_network_design, plan_production_publish, qc_fix_and_verify | corridorQcReportWorkflow, calculateSurfaceVolume, surfaceComparisonReportWorkflow, dataShortcutPublishSyncWorkflow, dataShortcutReferenceSyncWorkflow, projectStartupWorkflow, projectReferenceSetupWorkflow, drawingReadinessAuditWorkflow, getPipeNetwork, listPipePartsCatalog, resizePipeInNetwork, analyzePipeNetworkHydraulics, planProductionPublishWorkflow, qcFixAndVerifyWorkflow | no |
| `civil3d_workflow_corridor_qc_report` | workflow | — | corridorQcReportWorkflow | no |
| `civil3d_workflow_data_shortcut_publish_sync` | workflow | — | dataShortcutPublishSyncWorkflow | no |
| `civil3d_workflow_data_shortcut_reference_sync` | workflow | — | dataShortcutReferenceSyncWorkflow | no |
| `civil3d_workflow_drawing_readiness_audit` | workflow | — | drawingReadinessAuditWorkflow | yes |
| `civil3d_workflow_grading_surface_volume` | workflow | — | calculateSurfaceVolume | yes |
| `civil3d_workflow_pipe_network_design` | workflow | — | getPipeNetwork, listPipePartsCatalog, resizePipeInNetwork, analyzePipeNetworkHydraulics | no |
| `civil3d_workflow_plan_production_publish` | workflow | — | planProductionPublishWorkflow | no |
| `civil3d_workflow_project_reference_setup` | workflow | — | projectReferenceSetupWorkflow | no |
| `civil3d_workflow_project_startup` | workflow | — | projectStartupWorkflow | no |
| `civil3d_workflow_qc_fix_and_verify` | workflow | — | qcFixAndVerifyWorkflow | no |
| `civil3d_workflow_surface_comparison_report` | workflow | — | surfaceComparisonReportWorkflow | yes |
