name: Bug 报告
description: 报告一个缺陷
labels: ['bug']
body:
  - type: dropdown
    id: component
    attributes:
      label: 组件
      options:
        - Client（Windows 客户端）
        - Server（服务端）
        - 文档
    validations:
      required: true

  - type: input
    id: version
    attributes:
      label: 版本
      description: 见 Release 页面下载的版本号
      placeholder: '如 0.1.0'
    validations:
      required: true

  - type: textarea
    id: what-happened
    attributes:
      label: 问题描述
      description: 发生了什么？期望什么行为？
      placeholder: |
        1. ……
        2. ……
        3. ……之后
        期望：……
    validations:
      required: true

  - type: textarea
    id: logs
    attributes:
      label: 日志 / 截图
      description: 客户端设置窗口的状态、服务端日志、作业查询返回的内容，以及截图
      render: shell

  - type: dropdown
    id: os
    attributes:
      label: 操作系统
      options:
        - Windows 10
        - Windows 11
        - Windows Server
        - 其他
