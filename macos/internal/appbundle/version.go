package appbundle

import (
	"encoding/xml"
	"fmt"
	"regexp"
)

var bundleVersionPattern = regexp.MustCompile(`^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$`)

// Version reads the short version from a bundle's XML property list.
func Version(plist []byte) (string, error) {
	var bundle struct {
		XMLName    xml.Name `xml:"plist"`
		Dictionary struct {
			Entries []struct {
				XMLName xml.Name
				Text    string `xml:",chardata"`
			} `xml:",any"`
		} `xml:"dict"`
	}
	if err := xml.Unmarshal(plist, &bundle); err != nil {
		return "", fmt.Errorf("parse Info.plist: %w", err)
	}
	version := ""
	entries := bundle.Dictionary.Entries
	for index, entry := range entries {
		if entry.XMLName.Local != "key" || entry.Text != "CFBundleShortVersionString" {
			continue
		}
		if version != "" || index+1 >= len(entries) {
			return "", fmt.Errorf("invalid CFBundleShortVersionString in Info.plist")
		}
		value := entries[index+1]
		if value.XMLName.Local != "string" || !bundleVersionPattern.MatchString(value.Text) {
			return "", fmt.Errorf("invalid CFBundleShortVersionString in Info.plist")
		}
		version = value.Text
	}
	if version == "" {
		return "", fmt.Errorf("missing CFBundleShortVersionString in Info.plist")
	}
	return version, nil
}
