

// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System;
using System.Buffers.Text;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;

const string SysFsCgroupFileSystemPath = "/sys/fs/cgroup";
const string ProcMountInfoFilePath = "/proc/self/mountinfo";
const string ProcCGroupFilePath = "/proc/self/cgroup";

CGroupVersion cgroupVersion = new DriveInfo(SysFsCgroupFileSystemPath).DriveFormat switch
{
  "cgroup2fs" => CGroupVersion.CGroup2,
  "tmpfs" => CGroupVersion.CGroup1,
  _ => CGroupVersion.None,
};
Console.WriteLine($"cgroupVersion is {cgroupVersion}");

string subsystem = "cpu";

TryFindHierarchyMount(cgroupVersion, ProcMountInfoFilePath, subsystem, out string? hierarchyRoot, out string? hierarchyMount);
Console.WriteLine($"hierarchyMount is {hierarchyMount}");

TryFindCGroupPathForSubsystem(cgroupVersion, ProcCGroupFilePath, subsystem, out string? cgroupPathRelativeToMount);
Console.WriteLine($"cgroupPathRelativeToMount is {cgroupPathRelativeToMount}");

string cgroupPath = FindCGroupPath(hierarchyRoot, hierarchyMount, cgroupPathRelativeToMount);
Console.WriteLine($"cgroupPath is {cgroupPath}");

foreach (var file in Directory.GetFiles(cgroupPath))
{
  Console.WriteLine($"** {file}");
  try
  {
    Console.WriteLine(File.ReadAllText(file));
  }
  catch (Exception ex)
  {
    Console.WriteLine(ex.Message);
  }
}

bool TryFindHierarchyMount(CGroupVersion cgroupVersion, string mountInfoFilePath, string subsystem, [NotNullWhen(true)] out string? root, [NotNullWhen(true)] out string? path)
{
  Console.WriteLine("TryFindHierarchyMount");
  if (File.Exists(mountInfoFilePath))
  {
    Console.WriteLine(File.ReadAllText(mountInfoFilePath));
    try
    {
      using (var reader = new StreamReader(mountInfoFilePath))
      {
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
          // Look for an entry that has cgroup as the "filesystem type"
          // and, for cgroup1, that has options containing the specified subsystem
          // See man page for /proc/[pid]/mountinfo for details, e.g.:
          //     (1)(2)(3)   (4)   (5)      (6)      (7)   (8) (9)   (10)         (11)
          //     36 35 98:0 /mnt1 /mnt2 rw,noatime master:1 - ext3 /dev/root rw,errors=continue
          // but (7) is optional and could exist as multiple fields; the (8) separator marks
          // the end of the optional values.

          const string Separator = " - ";
          int endOfOptionalFields = line.IndexOf(Separator, StringComparison.Ordinal);
          if (endOfOptionalFields == -1)
          {
            // Malformed line.
            continue;
          }

          string postSeparatorLine = line.Substring(endOfOptionalFields + Separator.Length);
          string[] postSeparatorlineParts = postSeparatorLine.Split(' ');
          if (postSeparatorlineParts.Length < 3)
          {
            // Malformed line.
            continue;
          }

          if (cgroupVersion == CGroupVersion.CGroup1)
          {
            bool validCGroup1Entry = ((postSeparatorlineParts[0] == "cgroup") &&
                    (Array.IndexOf(postSeparatorlineParts[2].Split(','), subsystem) >= 0));
            if (!validCGroup1Entry)
            {
              continue;
            }
          }
          else if (cgroupVersion == CGroupVersion.CGroup2)
          {
            bool validCGroup2Entry = postSeparatorlineParts[0] == "cgroup2";
            if (!validCGroup2Entry)
            {
              continue;
            }

          }
          else
          {
            Debug.Fail($"Unexpected cgroup version \"{cgroupVersion}\"");
          }


          string[] lineParts = line.Substring(0, endOfOptionalFields).Split(' ');
          root = lineParts[3];
          path = lineParts[4];

          return true;
        }
      }
    }
    catch (Exception e)
    {
      Debug.Fail($"Failed to read or parse \"{ProcMountInfoFilePath}\": {e}");
    }
  }

  root = null;
  path = null;
  return false;
}

bool TryFindCGroupPathForSubsystem(CGroupVersion cgroupVersion, string procCGroupFilePath, string subsystem, [NotNullWhen(true)] out string? path)
{
  Console.WriteLine("TryFindCGroupPathForSubsystem");
  if (File.Exists(procCGroupFilePath))
  {
    Console.WriteLine(File.ReadAllText(procCGroupFilePath));
    try
    {
      using (var reader = new StreamReader(procCGroupFilePath))
      {
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
          string[] lineParts = line.Split(':');

          if (lineParts.Length != 3)
          {
            // Malformed line.
            continue;
          }

          if (cgroupVersion == CGroupVersion.CGroup1)
          {
            // cgroup v1: Find the first entry that has the subsystem listed in its controller
            // list. See man page for cgroups for /proc/[pid]/cgroups format, e.g:
            //     hierarchy-ID:controller-list:cgroup-path
            //     5:cpuacct,cpu,cpuset:/daemons
            if (Array.IndexOf(lineParts[1].Split(','), subsystem) < 0)
            {
              // Not the relevant entry.
              continue;
            }

            path = lineParts[2];
            return true;
          }
          else if (cgroupVersion == CGroupVersion.CGroup2)
          {
            // cgroup v2: Find the first entry that matches the cgroup v2 hierarchy:
            //     0::$PATH

            if ((lineParts[0] == "0") && (lineParts[1].Length == 0))
            {
              path = lineParts[2];
              return true;
            }
          }
          else
          {
            Debug.Fail($"Unexpected cgroup version: \"{cgroupVersion}\"");
          }
        }
      }
    }
    catch (Exception e)
    {
      Debug.Fail($"Failed to read or parse \"{procCGroupFilePath}\": {e}");
    }
  }

  path = null;
  return false;
}


string FindCGroupPath(string hierarchyRoot, string hierarchyMount, string cgroupPathRelativeToMount)
{
  Console.WriteLine($"FindCGroupPath {hierarchyRoot} {hierarchyMount} {cgroupPathRelativeToMount}");
  // For a host cgroup, we need to append the relative path.
  // The root and cgroup path can share a common prefix of the path that should not be appended.
  // Example 1 (docker):
  // hierarchyMount:               /sys/fs/cgroup/cpu
  // hierarchyRoot:                /docker/87ee2de57e51bc75175a4d2e81b71d162811b179d549d6601ed70b58cad83578
  // cgroupPathRelativeToMount:    /docker/87ee2de57e51bc75175a4d2e81b71d162811b179d549d6601ed70b58cad83578/my_named_cgroup
  // append to the cgroupPath:     /my_named_cgroup
  // final cgroupPath:             /sys/fs/cgroup/cpu/my_named_cgroup
  //
  // Example 2 (out of docker)
  // hierarchyMount:               /sys/fs/cgroup/cpu
  // hierarchyRoot:                /
  // cgroupPathRelativeToMount:    /my_named_cgroup
  // append to the cgroupPath:     /my_named_cgroup
  // final cgroupPath:             /sys/fs/cgroup/cpu/my_named_cgroup

  int commonPathPrefixLength = hierarchyRoot.Length;
  if ((commonPathPrefixLength == 1) || !cgroupPathRelativeToMount.StartsWith(hierarchyRoot, StringComparison.Ordinal))
  {
    commonPathPrefixLength = 0;
  }

  var res = string.Concat(hierarchyMount, cgroupPathRelativeToMount.AsSpan(commonPathPrefixLength));
  return res;
}

enum CGroupVersion { None, CGroup1, CGroup2 };
