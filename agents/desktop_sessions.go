package agents

import (
	"sort"
	"strconv"
	"strings"
)

type desktopSession struct {
	project   Project
	ID        string `json:"id"`
	Title     string `json:"title"`
	Cwd       string `json:"cwd"`
	UpdatedAt int64  `json:"updatedAt"`
	Status    string `json:"status"`
	CanSend   bool   `json:"canSend"`
}

type desktopCursor struct {
	stamp int64
	id    string
}

func parseDesktopCursor(project, cursor string) (desktopCursor, bool) {
	current, err := decodeScope(cursor, project)
	if err != nil {
		return desktopCursor{}, false
	}
	if current.Page == "" {
		return desktopCursor{}, true
	}
	raw, id, found := strings.Cut(current.Page, "|")
	stamp, err := strconv.ParseInt(raw, 10, 64)
	return desktopCursor{stamp: stamp, id: id}, found && err == nil && stamp >= 0 && safeTaskID.MatchString(id)
}

func desktopSessionPage(providerID string, rows []desktopSession, project, selected string, page desktopCursor) (int, Response) {
	anchor, anchorID := page.stamp, page.id
	sort.Slice(rows, func(i, j int) bool {
		if rows[i].UpdatedAt != rows[j].UpdatedAt {
			return rows[i].UpdatedAt > rows[j].UpdatedAt
		}
		return rows[i].ID < rows[j].ID
	})
	response := Response{OK: true, Source: "desktop", Projects: []Project{}, CanCreateChat: project == ""}
	known := make(map[string]bool)
	seen := make(map[string]bool)
	var last desktopSession
	for _, row := range rows {
		if !safeTaskID.MatchString(row.ID) || seen[row.ID] {
			continue
		}
		seen[row.ID] = true
		state := row.Status
		switch state {
		case "running", "waiting", "idle", "completed", "failed", "interrupted":
		default:
			state = "unknown"
		}
		if row.ID == selected {
			response.SelectedTaskStatus = &TaskStatus{ID: providerID + ":" + row.ID, Status: state}
		}
		root := row.project
		if root.ID == "" {
			root = cwdProject(row.Cwd)
		}
		if root.ID != "" && !known[root.ID] {
			known[root.ID] = true
			response.Projects = append(response.Projects, Project{ID: root.ID, Title: root.Title})
		}
		if project != "" && root.ID != project {
			continue
		}
		if !response.CanCreateChat && availableDirectory([]string{row.Cwd}) != "" {
			response.CanCreateChat = true
		}
		if anchorID != "" && (row.UpdatedAt > anchor || (row.UpdatedAt == anchor && row.ID <= anchorID)) {
			continue
		}
		if len(response.Tasks) == pageSize {
			if response.NextCursor == "" {
				response.NextCursor = scopedCursor{Scope: project, Page: strconv.FormatInt(last.UpdatedAt, 10) + "|" + last.ID}.encode()
			}
			continue
		}
		response.Tasks = append(response.Tasks, Task{ID: providerID + ":" + row.ID, Title: title(row.Title, root.Title),
			UpdatedAt: row.UpdatedAt, Status: state, CanSend: row.CanSend, ProjectID: root.ID, ProjectTitle: root.Title})
		last = row
	}
	if selected != "" && !seen[selected] {
		response.UnavailableTaskID = providerID + ":" + selected
	}
	return 200, response
}
